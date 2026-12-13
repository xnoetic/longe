import { useCallback, useEffect, useState } from 'react'
import type { Context } from '@longe/cordis'
import { Button, Input, Switch } from '@longe/client-ui-primitives'
import {
  CONSOLE_PANELS, CONSOLE_STORE, useLocaleBind,
  type ConsoleDispatchResult, type ConsoleEventContract,
  type ConsoleListenersSnapshot, type ConsolePanelProps,
  type ConsoleTracesResult,
} from '../../../client-cordis-console/src/client/shared.js'
import type { LocaleRuntime } from '../../../../../packages/client/locale/src/client/index.js'

const NS = 'cordis.console.events'
export const inject = [CONSOLE_PANELS, CONSOLE_STORE, 'locale']

const MODES = ['emit', 'parallel', 'serial', 'bail', 'waterfall', 'contained'] as const

const en = {
  events: 'Events', loading: 'Reading the event bus…',
  listeners: 'Listener registry', contracts: 'dispatchable demo events',
  event: 'event', owner: 'owner fiber', scoped: 'scoped', filtered: 'filtered',
  none: 'No listeners registered on this bus.',
  dispatch: 'Manual dispatch', mode: 'mode', args: 'args (JSON array)',
  run: 'Dispatch', running: 'Dispatching…',
  contractHint: 'Only allowlisted demo events with declared parameter contracts can be dispatched.',
  argsInvalid: 'args must be a JSON array',
  result: 'result', fault: 'fault', elapsed: 'elapsed', firedAsync: 'contained — listeners settle asynchronously',
  trace: 'Dispatch tracing', traceOn: 'tracing', traceOff: 'off',
  foreign: 'a foreign tracer owns the bus — recorder left untouched',
  refresh: 'Refresh', clear: 'Clear', count: 'buffered', total: 'total',
  index: '#', listenerFiber: 'listener fiber', micros: 'µs',
  window: 'this dispatch window', noTraces: 'No recorded listener invocations.',
}
const zh: typeof en = {
  events: '事件', loading: '正在读取事件总线…',
  listeners: '监听器注册表', contracts: '可派发 demo 事件',
  event: '事件', owner: '归属 fiber', scoped: 'scoped', filtered: 'filtered',
  none: '总线上没有注册监听器。',
  dispatch: '手动派发', mode: '模式', args: '参数（JSON 数组）',
  run: '派发', running: '派发中…',
  contractHint: '只有声明过参数契约的白名单 demo 事件允许手动派发。',
  argsInvalid: 'args 必须是 JSON 数组',
  result: '返回值', fault: '故障', elapsed: '耗时', firedAsync: 'contained——监听器异步完成',
  trace: '派发追踪', traceOn: '追踪中', traceOff: '关闭',
  foreign: '总线上是外部 tracer——recorder 未被触碰',
  refresh: '刷新', clear: '清空', count: '缓冲', total: '累计',
  index: '#', listenerFiber: '监听器 fiber', micros: '微秒',
  window: '本次派发窗口', noTraces: '没有已记录的监听器调用。',
}

export function apply(ctx: Context): void {
  const panels = ctx[CONSOLE_PANELS]
  const locale = ctx.locale
  ctx.effect(() => locale.register(NS, 'en', en), `${NS}: en`)
  ctx.effect(() => locale.register(NS, 'zh', zh), `${NS}: zh`)
  ctx.effect(() => panels.register({
    key: 'events', order: 36, title: { en: en.events, zh: zh.events },
    component: (props: ConsolePanelProps) => <EventsPanel {...props} locale={locale} />,
  }), `${NS}: panel`)
}

/**
 * 事件总线面板（#196）：监听器注册表 + 手动派发控制台 + 派发追踪。
 * 手动派发只接受服务端白名单内的 demo 事件；trace 开关只安装本面板后端的
 * recorder，foreign tracer 一律如实显示、不覆盖。
 */
function EventsPanel({ store, locale }: ConsolePanelProps & { locale: LocaleRuntime }) {
  const t = useLocaleBind(locale, NS)
  const [snapshot, setSnapshot] = useState<ConsoleListenersSnapshot | undefined>()
  const [traces, setTraces] = useState<ConsoleTracesResult | undefined>()
  const [contract, setContract] = useState<ConsoleEventContract | undefined>()
  const [mode, setMode] = useState<(typeof MODES)[number]>('emit')
  const [argsText, setArgsText] = useState('[]')
  const [result, setResult] = useState<ConsoleDispatchResult | undefined>()
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  const refreshListeners = useCallback(async () => {
    setSnapshot(await store.call<ConsoleListenersSnapshot>('events/listeners', {}))
  }, [store])
  const refreshTraces = useCallback(async () => {
    setTraces(await store.call<ConsoleTracesResult>('events/traces', {}))
  }, [store])

  useEffect(() => { void refreshListeners(); void refreshTraces() }, [refreshListeners, refreshTraces])
  // 追踪开启期间轮询缓冲；关闭时不打额外请求。
  useEffect(() => {
    if (!traces?.tracing) return
    const timer = setInterval(() => { void refreshTraces() }, 1500)
    return () => clearInterval(timer)
  }, [traces?.tracing, refreshTraces])

  const act = async (work: () => Promise<void>) => {
    setBusy(true); setError('')
    try { await work() } catch (failure) { setError(failure instanceof Error ? failure.message : String(failure)) }
    finally { setBusy(false) }
  }

  const dispatch = () => act(async () => {
    let args: unknown[]
    try {
      const parsed: unknown = JSON.parse(argsText || '[]')
      if (!Array.isArray(parsed)) throw new Error(t('argsInvalid'))
      args = parsed
    } catch (parse) {
      throw parse instanceof Error && parse.message === t('argsInvalid') ? parse : new Error(t('argsInvalid'))
    }
    const outcome = await store.call<ConsoleDispatchResult>('events/dispatch', {
      event: contract?.event, mode, args,
    })
    setResult(outcome)
    await refreshTraces()
    await refreshListeners()
  })

  const toggleTracing = (enabled: boolean) => act(async () => {
    await store.call('events/trace', { enabled })
    await refreshTraces()
  })

  if (!snapshot || !traces) return <p>{t('loading')}</p>

  return <section data-testid="events-panel"><h2>{t('events')}</h2>

    <h3>{t('dispatch')}</h3>
    <div className="cc-kv">
      <label>{t('event')}{' '}
        <select aria-label="demo event" value={contract?.event ?? ''}
          onChange={event => setContract(snapshot.contracts.find(item => item.event === event.target.value))}>
          <option value="" disabled>{t('contracts')}</option>
          {snapshot.contracts.map(item => <option key={item.event} value={item.event}>{item.event}</option>)}
        </select>
      </label>
      <label>{t('mode')}{' '}
        <select aria-label="dispatch mode" value={mode}
          onChange={event => setMode(event.target.value as (typeof MODES)[number])}>
          {MODES.map(item => <option key={item} value={item}>{item}</option>)}
        </select>
      </label>
      <label>{t('args')}{' '}
        <Input aria-label="dispatch args" value={argsText} onChange={event => setArgsText(event.target.value)} />
      </label>
      <Button variant="primary" className="cc-btn-primary" disabled={busy || !contract}
        onClick={() => { void dispatch() }}>{busy ? t('running') : t('run')}</Button>
    </div>
    <p className="cc-hint">{t('contractHint')}{contract ? ` ${contract.event}: ${contract.summary}` : ''}</p>
    {error && <p role="alert" className="error">{error}</p>}
    {result && <div className="cc-card" data-testid="dispatch-result">
      <div className="cc-kv">
        <span>{result.event} <b>{result.mode}</b></span>
        <span>{t('elapsed')}: <b>{result.elapsedMicroseconds}{t('micros')}</b></span>
        {!result.settled && <span className="cc-badge warn">{t('firedAsync')}</span>}
      </div>
      {result.fault !== null
        ? <p role="alert" className="error">{result.faultType}: {result.fault}</p>
        : <p>{t('result')}: <code>{JSON.stringify(result.result)}</code></p>}
      {result.traced && result.traces !== null && <details>
        <summary>{t('window')} ({result.traces.length})</summary>
        <ul className="cc-mini">{result.traces.map((trace, index) =>
          <li key={index}>#{trace.listenerIndex} <b>{trace.event}</b> {trace.mode} · {trace.elapsedMicroseconds}µs
            {trace.fault !== null && <span className="cc-badge bad">{trace.fault}</span>}</li>)}</ul>
      </details>}
    </div>}

    <h3>{t('trace')}</h3>
    <div className="cc-kv">
      <Switch checked={traces.tracing} disabled={busy || traces.foreign}
        label={traces.tracing ? t('traceOn') : t('traceOff')}
        onChange={checked => { void toggleTracing(checked) }} />
      <span className={`cc-badge${traces.tracing ? ' ok' : ''}`}>{traces.tracing ? t('traceOn') : t('traceOff')}</span>
      {traces.foreign && <span className="cc-badge warn">{t('foreign')}</span>}
      <span>{t('count')}: <b>{traces.count}</b></span>
      <span>{t('total')}: <b>{traces.total}</b></span>
      <Button variant="outline" disabled={busy} onClick={() => { void refreshTraces() }}>{t('refresh')}</Button>
      <Button variant="outline" disabled={busy} onClick={() => { void act(async () => {
        setTraces(await store.call<ConsoleTracesResult>('events/traces', { clear: true }))
      }) }}>{t('clear')}</Button>
    </div>
    {traces.traces.length === 0 ? <p>{t('noTraces')}</p> : <ul className="cc-mini" data-testid="trace-list">
      {traces.traces.slice(-60).reverse().map((trace, index) =>
        <li key={`${trace.event}:${trace.listenerIndex}:${index}`}>
          <b>{trace.event}</b> {trace.mode} #{trace.listenerIndex} · {trace.elapsedMicroseconds}µs
          {trace.listenerFiberId !== null && <> · {trace.listenerFiberId}</>}
          {trace.fault !== null && <span className="cc-badge bad">{trace.fault}</span>}
        </li>)}
    </ul>}

    <h3>{t('listeners')} ({snapshot.listeners.length})</h3>
    {snapshot.listeners.length === 0 ? <p>{t('none')}</p> : <ul className="rows" data-testid="listener-list">
      {snapshot.listeners.map((listener, index) =>
        <li key={`${listener.event}:${index}`}>
          <div className="cc-kv">
            <span><i className="cc-dot ok" aria-hidden="true" /> <b>{listener.event}</b></span>
            {listener.ownerFiberId !== null && <span>{t('owner')}: <b>{listener.ownerFiberId}</b></span>}
            {listener.scoped && <span className="cc-badge">{t('scoped')}</span>}
            {listener.filtered && <span className="cc-badge warn">{t('filtered')}</span>}
          </div>
        </li>)}
    </ul>}
  </section>
}
