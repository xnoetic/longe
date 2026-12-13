import type { Context } from '@longe/cordis'
import { useState, type ReactNode } from 'react'
import { Button } from '@longe/client-ui-primitives'
import {
  CONSOLE_PANELS, CONSOLE_STORE, useConsoleFacts, useConsoleState, useLocaleBind,
  type ConsoleFiber, type ConsolePanelProps,
} from '../../../client-cordis-console/src/client/shared.js'
import type { LocaleRuntime } from '../../../../../packages/client/locale/src/client/index.js'

const NS = 'cordis.console.fibers'
export const inject = [CONSOLE_PANELS, CONSOLE_STORE, 'locale']

const en = {
  fibers: 'Fibers', empty: 'No fibers', inject: 'Inject', missing: 'Missing',
  timeline: 'Timeline (this fiber)', generation: 'gen', bucket: 'bucket', phase: 'phase',
  publishedBy: 'published by', reserved: 'reserved — not published',
  unknown: 'unknown — no provider in this process',
  pendingNote: 'declared inject, not yet satisfied for this fiber',
  restart: 'Restart', restartHint: 'restart this row’s fiber (revision-anchored)',
}
const zh: typeof en = {
  fibers: 'Fiber', empty: '暂无 fiber', inject: '注入', missing: '缺失',
  timeline: '时间线（本 fiber）', generation: '代', bucket: '桶', phase: '阶段',
  publishedBy: '发布者', reserved: '已保留——未发布',
  unknown: '未知——本进程内无提供者',
  pendingNote: '已声明 inject，本 fiber 尚未满足',
  restart: '重启', restartHint: '重启此行 fiber（校验锚定当前修订）',
}

export function apply(ctx: Context): void {
  const panels = ctx[CONSOLE_PANELS]
  const locale = ctx.locale
  ctx.effect(() => locale.register(NS, 'en', en), `${NS}: en`)
  ctx.effect(() => locale.register(NS, 'zh', zh), `${NS}: zh`)
  ctx.effect(() => panels.register({
    key: 'fibers', order: 20, title: { en: en.fibers, zh: zh.fibers },
    component: (props: ConsolePanelProps) => <FibersPanel {...props} locale={locale} />,
  }), `${NS}: panel`)
}

const dotOf = (phase: string) => phase === 'active' ? 'ok' : phase === 'failed' ? 'bad' : 'warn'

/**
 * fiber 面板：按 `parentFiberId` 还原树（父不在当前快照时挂回根层），
 * 每 fiber 带 phase×generation 时间线（来自事实环）与 missing→候选诚实标注：
 * 「unknown（进程内没有该 key）」与「confirmed-missing（有提供者但未对本 fiber 满足）」分开。
 */
function FibersPanel({ store, locale }: ConsolePanelProps & { locale: LocaleRuntime }) {
  const t = useLocaleBind(locale, NS)
  const state = useConsoleState(store)
  const facts = useConsoleFacts(store)
  const [restartNote, setRestartNote] = useState('')
  const [busy, setBusy] = useState(false)
  if (!state) return <p>{t('empty')}</p>
  const restart = (fiber: ConsoleFiber) => {
    // 校验锚定此刻快照：fiber 代与 revision 任何一个先变都走结构化拒绝。
    setBusy(true); setRestartNote('')
    void store.call<{ outcome: string }>('fibers/restart', {
      fiberId: fiber.fiberId, generation: fiber.generation, baseRevision: state.revision,
    }).then(result => setRestartNote(`${fiber.fiberId}: ${result.outcome}`))
      .catch(reason => setRestartNote(`${fiber.fiberId}: ${String(reason)}`))
      .finally(() => { setBusy(false); void store.refresh() })
  }
  const ids = new Set(state.fibers.map(fiber => fiber.fiberId))
  const childrenOf = new Map<string | undefined, ConsoleFiber[]>()
  for (const fiber of state.fibers) {
    const parent = fiber.parentFiberId != null && ids.has(fiber.parentFiberId) ? fiber.parentFiberId : undefined
    const list = childrenOf.get(parent) ?? []
    list.push(fiber)
    childrenOf.set(parent, list)
  }
  const candidate = (name: string) => {
    const service = state.services.find(item => item.key === name)
    if (service === undefined) return t('unknown')
    if (!service.published) return t('reserved')
    return `${t('publishedBy')} ${service.ownerFiberId ?? 'root'} · ${t('generation')} ${service.generation}`
  }
  const timelineOf = (fiberId: string) => facts
    .filter(fact => fact.event === 'fiber' && (fact.data as { fiberId?: string }).fiberId === fiberId)
    .slice(-8)
  const node = (fiber: ConsoleFiber): ReactNode => {
    const timeline = timelineOf(fiber.fiberId)
    const children = childrenOf.get(fiber.fiberId) ?? []
    return <li key={fiber.fiberId}><details open>
      <summary><i className={`cc-dot ${dotOf(fiber.phase)}`} aria-hidden="true" />{fiber.phase} · {fiber.pluginTypeName} <small>{t('generation')} {fiber.generation} · {fiber.bucket}</small></summary>
      <div className="cc-kv"><span>fiber</span><b>{fiber.fiberId}</b>{fiber.rowId && <><span>row</span><b>{fiber.rowId}</b></>}{fiber.parentFiberId && <><span>parent</span><b>{fiber.parentFiberId}</b></>}
        {fiber.rowId != null && fiber.rowId !== state.selfRowId &&
          <Button variant="outline" disabled={busy} title={t('restartHint')} data-testid={`restart-${fiber.fiberId}`}
            onClick={() => restart(fiber)}>{t('restart')}</Button>}</div>
      {fiber.failure && <p className="error">{fiber.failure}</p>}
      <h3>{t('inject')}</h3><pre>{fiber.inject.join('\n') || '—'}</pre>
      <h3>{t('missing')}</h3>
      {fiber.missing.length === 0 ? <p>—</p> : <ul className="cc-mini">{fiber.missing.map(name =>
        <li key={name}><code>{name}</code> — {candidate(name)} · {t('pendingNote')}</li>)}</ul>}
      {timeline.length > 0 && <>
        <h3>{t('timeline')}</h3>
        <ul className="cc-mini">{timeline.map(fact => {
          const data = fact.data as { generation?: number; phase?: string; failure?: string }
          return <li key={fact.seq}>#{fact.seq} · {t('generation')} {data.generation ?? '?'} · {data.phase ?? '?'}{data.failure ? ` · ${data.failure}` : ''}</li>
        })}</ul>
      </>}
      {children.length > 0 && <ul className="cc-children">{children.map(node)}</ul>}
    </details></li>
  }
  const roots = childrenOf.get(undefined) ?? []
  return <section><h2>{t('fibers')}</h2>
    {restartNote && <p role="status" data-testid="restart-result">{restartNote}</p>}
    {roots.length === 0 ? <p>{t('empty')}</p> : <ul className="rows">{roots.map(node)}</ul>}
  </section>
}
