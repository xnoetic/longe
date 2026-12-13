import type { Context } from '@longe/cordis'
import { useEffect, useRef, useState } from 'react'
import { Button } from '@longe/client-ui-primitives'
import {
  CONSOLE_PANELS, CONSOLE_STORE, useConsoleState, useLocaleBind, type ConsolePanelProps,
} from '../../../client-cordis-console/src/client/shared.js'
import type { LocaleRuntime } from '../../../../../packages/client/locale/src/client/index.js'

const NS = 'cordis.console.log'
export const inject = [CONSOLE_PANELS, CONSOLE_STORE, 'locale']

const en = {
  logs: 'Live logs', follow: 'Follow', source: 'Source', all: 'All sources',
  empty: 'No log lines', note: 'Live, bounded process buffer — no durable replay.',
  live: 'LIVE', loading: 'Reading live runtime…', lines: 'lines',
}
const zh: typeof en = {
  logs: '实时日志', follow: '跟随', source: '来源', all: '全部来源',
  empty: '暂无日志', note: '进程内实时有界缓冲——不提供持久回放。',
  live: '实时', loading: '正在读取实际运行时…', lines: '行',
}

export function apply(ctx: Context): void {
  const panels = ctx[CONSOLE_PANELS]
  const locale = ctx.locale
  ctx.effect(() => locale.register(NS, 'en', en), `${NS}: en`)
  ctx.effect(() => locale.register(NS, 'zh', zh), `${NS}: zh`)
  ctx.effect(() => panels.register({
    key: 'log', order: 60, title: { en: en.logs, zh: zh.logs },
    component: (props: ConsolePanelProps) => <LogPanel {...props} locale={locale} />,
  }), `${NS}: panel`)
}

/** 日志面板：source 过滤 + follow 跟随滚动；数据来自 store 的有界合并（LOG_CAP）。 */
function LogPanel({ store, locale }: ConsolePanelProps & { locale: LocaleRuntime }) {
  const t = useLocaleBind(locale, NS)
  const state = useConsoleState(store)
  const [sourceFilter, setSourceFilter] = useState('')
  const [follow, setFollow] = useState(true)
  const frame = useRef<HTMLPreElement>(null)
  const logs = state?.logs ?? []
  const count = logs.length
  useEffect(() => {
    if (follow) frame.current?.scrollTo({ top: frame.current.scrollHeight })
  }, [count, follow])
  if (!state) return <p>{t('loading')}</p>
  const sources = [...new Set(logs.map(line => line.source))].sort()
  const visible = sourceFilter === '' ? logs : logs.filter(line => line.source === sourceFilter)
  return <section className="cc-terminal"><h2>{t('logs')}</h2><p>{t('note')}</p>
    <div className="toolbar">
      <select aria-label={t('source')} value={sourceFilter} onChange={event => setSourceFilter(event.target.value)}>
        <option value="">{t('all')}</option>
        {sources.map(source => <option key={source} value={source}>{source}</option>)}
      </select>
      <Button variant="outline" aria-pressed={follow} onClick={() => setFollow(!follow)}>{t('follow')}</Button>
      <small>{visible.length} {t('lines')}</small>
    </div>
    <div className="cc-term-frame"><div className="cc-term-bar" aria-hidden="true"><i /><i /><i /><span className="cc-term-live">{t('live')}</span></div>
      <pre className="log" ref={frame}>{visible.map(line => `${line.seq} ${line.at} [${line.source}] ${line.line}`).join('\n') || t('empty')}</pre>
    </div>
  </section>
}
