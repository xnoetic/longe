import { useCallback, useEffect, useState } from 'react'
import type { Context } from '@longe/cordis'
import { Button } from '@longe/client-ui-primitives'
import {
  CONSOLE_PANELS, CONSOLE_STORE, useLocaleBind,
  type ConsolePanelProps, type ConsoleScopeNode, type ConsoleScopesResult,
} from '../../../client-cordis-console/src/client/shared.js'
import type { LocaleRuntime } from '../../../../../packages/client/locale/src/client/index.js'

const NS = 'cordis.console.scopes'
export const inject = [CONSOLE_PANELS, CONSOLE_STORE, 'locale']

const en = {
  scopes: 'Effect scopes', loading: 'Reading the scope tree…',
  refresh: 'Refresh', scope: 'scope', fiber: 'fiber',
  cancelled: 'cancellation requested',
  disposers: 'Disposers (real dispose order — LIFO, after children)',
  residue: 'cleanup residue', childResidue: 'child residue',
  notRooted: 'This context is bounded — showing the panel context subtree, not the process root.',
  empty: 'No children, no disposers.',
}
const zh: typeof en = {
  scopes: 'Effect scope', loading: '正在读取 scope 树…',
  refresh: '刷新', scope: 'scope', fiber: 'fiber',
  cancelled: '已请求取消',
  disposers: 'Disposer（真实回收顺序——LIFO，在 children 之后）',
  residue: '清理残留', childResidue: '子级残留',
  notRooted: '该 context 有边界——显示的是本面板 context 子树，不是进程根。',
  empty: '没有子级，也没有 disposer。',
}

export function apply(ctx: Context): void {
  const panels = ctx[CONSOLE_PANELS]
  const locale = ctx.locale
  ctx.effect(() => locale.register(NS, 'en', en), `${NS}: en`)
  ctx.effect(() => locale.register(NS, 'zh', zh), `${NS}: zh`)
  ctx.effect(() => panels.register({
    key: 'scopes', order: 37, title: { en: en.scopes, zh: zh.scopes },
    component: (props: ConsolePanelProps) => <ScopesPanel {...props} locale={locale} />,
  }), `${NS}: panel`)
}

/** 一个 scope 节点：状态徽标 + dispose 顺序预览（children 先于自身 disposers）。 */
function ScopeNode({ node, t }: { node: ConsoleScopeNode; t: (key: string) => string }) {
  return <li data-testid={`scope-${node.scopeId}`}>
    <div className="cc-kv">
      <span><i className={`cc-dot${node.state === 'active' && !node.cancellationRequested ? ' ok' : ' bad'}`} aria-hidden="true" /> <b>{t('scope')} {node.scopeId}</b></span>
      <span className={`cc-badge${node.state === 'active' ? ' ok' : ' bad'}`}>{node.state}</span>
      {node.cancellationRequested && <span className="cc-badge warn">{t('cancelled')}</span>}
      {node.fiberId !== null && <span>{t('fiber')}: <b>{node.fiberId}</b></span>}
      {node.cleanupResidue > 0 && <span className="cc-badge bad">{t('residue')}: {node.cleanupResidue}</span>}
      {node.childCleanupResidue > 0 && <span className="cc-badge bad">{t('childResidue')}: {node.childCleanupResidue}</span>}
    </div>
    {node.disposers.length > 0 && <details>
      <summary>{t('disposers')} ({node.disposers.length})</summary>
      <ol className="cc-mini">{node.disposers.map((label, index) =>
        <li key={`${index}:${label}`}><code>{label}</code></li>)}</ol>
    </details>}
    {node.children.length > 0 && <ul>
      {node.children.map(child => <ScopeNode key={child.scopeId} node={child} t={t} />)}
    </ul>}
  </li>
}

/** EffectScope 检查器（#196）：递归渲染真实 dispose 顺序的 scope 树快照。 */
function ScopesPanel({ store, locale }: ConsolePanelProps & { locale: LocaleRuntime }) {
  const t = useLocaleBind(locale, NS)
  const [result, setResult] = useState<ConsoleScopesResult | undefined>()
  const [error, setError] = useState('')
  const refresh = useCallback(async () => {
    try {
      setResult(await store.call<ConsoleScopesResult>('scopes', {}))
      setError('')
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : String(failure))
    }
  }, [store])
  useEffect(() => { void refresh() }, [refresh])

  return <section data-testid="scopes-panel"><h2>{t('scopes')}</h2>
    <div className="cc-kv">
      <Button variant="outline" onClick={() => { void refresh() }}>{t('refresh')}</Button>
      {result && !result.rooted && <span className="cc-badge warn">{t('notRooted')}</span>}
    </div>
    {error && <p role="alert" className="error">{error}</p>}
    {!result ? <p>{t('loading')}</p> : <ul className="rows">
      <ScopeNode node={result.scope} t={t} />
    </ul>}
  </section>
}
