import type { Context } from '@longe/cordis'
import { useRef, useState } from 'react'
import { Button } from '@longe/client-ui-primitives'
import {
  CONSOLE_PANELS, CONSOLE_STORE, useConsoleFacts, useConsoleState, useLocaleBind,
  type ConsoleEnvPreview, type ConsolePanelProps, type ConsolePatchPreview,
} from '../../../client-cordis-console/src/client/shared.js'
import type { LocaleRuntime } from '../../../../../packages/client/locale/src/client/index.js'

const NS = 'cordis.console.composition'
export const inject = [CONSOLE_PANELS, CONSOLE_STORE, 'locale']

const en = {
  composition: 'Composition', rows: 'Declared rows', catalog: 'Catalog', rendered: 'Rendered YAML',
  patch: 'YAML patch', preview: 'Preview', apply: 'Apply patch', env: 'Env preview',
  confirm: 'Apply this patch to the running composition?',
  self: 'This patch changes the console itself. Its connection may close.',
  valid: 'Preview valid', invalid: 'Preview invalid', settled: 'Operation settled',
  enabled: 'Enabled', disabled: 'Disabled', error: 'Operation failed', empty: 'No rows',
  loading: 'Reading live runtime…', mounted: 'mounted', notMounted: 'not mounted',
  diff: 'Rendered diff', noDiff: 'Rendered YAML identical to the current composition.',
  updates: 'Update facts', variables: 'Environment variables', resolvedYaml: 'Resolved YAML',
  variable: 'variable', fallback: 'fallback', set: 'set', unset: 'unset', resolved: 'resolved',
  schemaHint: 'Patch schema: patches is a list; a targeted entry takes id (required), name check, replaceName, disabled, config; a top-level insert entry appends rows. ${VAR} and ${VAR:-fallback} resolve from the host environment — env preview shows the exact substitution before preview/apply.',
}
const zh: typeof en = {
  composition: '组合', rows: '已声明行', catalog: '目录', rendered: '渲染后 YAML',
  patch: 'YAML 补丁', preview: '预览', apply: '应用补丁', env: '环境预览',
  confirm: '将此补丁应用到正在运行的组合？',
  self: '补丁会更改控制台自身，连接可能关闭。',
  valid: '预览有效', invalid: '预览无效', settled: '操作已收敛',
  enabled: '已启用', disabled: '已禁用', error: '操作失败', empty: '暂无行',
  loading: '正在读取实际运行时…', mounted: '已挂载', notMounted: '未挂载',
  diff: '渲染差异', noDiff: '渲染后 YAML 与当前组合一致。',
  updates: '更新事实', variables: '环境变量', resolvedYaml: '替换后 YAML',
  variable: '变量', fallback: '回退值', set: '已设置', unset: '未设置', resolved: '替换值',
  schemaHint: '补丁模式：patches 是一个列表；定向条目取 id（必填）、name 校验、replaceName、disabled、config；顶层 insert 条目追加行。${VAR} 与 ${VAR:-fallback} 从宿主环境替换——预览/应用前先用环境预览看真实替换结果。',
}

/** 逐行 LCS diff：候选渲染 YAML（新）对当前 state.yaml（旧），只产出 add/del/context。 */
interface DiffLine { kind: 'same' | 'add' | 'del'; text: string }
function diffLines(before: string, after: string): DiffLine[] {
  const a = before.split('\n')
  const b = after.split('\n')
  const lcs: number[][] = Array.from({ length: a.length + 1 }, () => new Array<number>(b.length + 1).fill(0))
  for (let i = a.length - 1; i >= 0; i--) {
    for (let j = b.length - 1; j >= 0; j--) {
      lcs[i]![j] = a[i] === b[j] ? lcs[i + 1]![j + 1]! + 1 : Math.max(lcs[i + 1]![j]!, lcs[i]![j + 1]!)
    }
  }
  const lines: DiffLine[] = []
  let i = 0
  let j = 0
  while (i < a.length && j < b.length) {
    if (a[i] === b[j]) { lines.push({ kind: 'same', text: a[i]! }); i++; j++ }
    else if (lcs[i + 1]![j]! >= lcs[i]![j + 1]!) { lines.push({ kind: 'del', text: a[i]! }); i++ }
    else { lines.push({ kind: 'add', text: b[j]! }); j++ }
  }
  while (i < a.length) lines.push({ kind: 'del', text: a[i++]! })
  while (j < b.length) lines.push({ kind: 'add', text: b[j++]! })
  return lines
}

export function apply(ctx: Context): void {
  const panels = ctx[CONSOLE_PANELS]
  const locale = ctx.locale
  ctx.effect(() => locale.register(NS, 'en', en), `${NS}: en`)
  ctx.effect(() => locale.register(NS, 'zh', zh), `${NS}: zh`)
  ctx.effect(() => panels.register({
    key: 'composition', order: 10, title: { en: en.composition, zh: zh.composition },
    component: (props: ConsolePanelProps) => <CompositionPanel {...props} locale={locale} />,
  }), `${NS}: panel`)
}

type PatchOperation = 'patch/preview' | 'patch/env' | 'patch/apply'

/** 组合面板：声明行（含来源与挂载 fiber）、catalog、渲染 YAML、env 预览、行级 diff 与补丁事务。 */
function CompositionPanel({ store, locale }: ConsolePanelProps & { locale: LocaleRuntime }) {
  const t = useLocaleBind(locale, NS)
  const state = useConsoleState(store)
  const facts = useConsoleFacts(store)
  const [yaml, setYaml] = useState('patches:\n  - insert: []')
  const [preview, setPreview] = useState<ConsolePatchPreview>()
  const [envPreview, setEnvPreview] = useState<ConsoleEnvPreview>()
  const generation = useRef(0)
  const [active, setActive] = useState<PatchOperation | null>(null)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  if (!state) return <p>{t('loading')}</p>
  const busy = active !== null
  const canApply = !busy && preview?.valid && !state.disposalRequired
  const edit = (value: string) => {
    // 改回原文也是新草稿。已提交的写操作仍须报告结果。
    generation.current++
    setYaml(value)
    setPreview(undefined)
    setEnvPreview(undefined)
    if (active !== 'patch/apply') { setNotice(''); setError('') }
  }
  const act = async (operation: PatchOperation) => {
    if (busy) return
    const issued = generation.current
    const current = () => operation === 'patch/apply' || issued === generation.current
    if (operation === 'patch/apply') {
      if (!canApply || !preview) return
      const changesSelf = preview.rows.some(row => row.id === state.selfRowId && row.change !== 'retained')
      if (!confirm(t('confirm') + (changesSelf ? '\n' + t('self') : ''))) return
    }
    setActive(operation)
    setError('')
    setNotice('')
    try {
      if (operation === 'patch/preview') {
        setPreview(undefined)
        const result = await store.call<ConsolePatchPreview>(operation, { yaml })
        if (!current()) return
        setPreview(result)
      } else if (operation === 'patch/env') {
        setEnvPreview(undefined)
        const result = await store.call<ConsoleEnvPreview>(operation, { yaml })
        if (!current()) return
        setEnvPreview(result)
      } else if (preview) {
        setPreview(undefined)
        const result = await store.call<{ completed: boolean; outcome: string; failure?: string }>(
          operation, { yaml, baseRevision: preview.baseRevision },
        )
        if (!result.completed) throw new Error([result.outcome, result.failure].filter(Boolean).join(': '))
      }
      setNotice(t('settled'))
    } catch (reason) {
      if (current()) setError(String(reason))
    } finally {
      try { await store.refresh() } catch (reason) {
        if (current()) setError(previous => [previous, String(reason)].filter(Boolean).join(' · '))
      }
      setActive(null)
    }
  }
  const fiberById = new Map(state.fibers.map(fiber => [fiber.fiberId, fiber]))
  const mounted = new Set(state.rows.map(row => row.name))
  const dotOf = (phase?: string) => phase === 'active' ? 'ok' : phase === 'failed' ? 'bad' : 'warn'
  const updates = facts.filter(fact => fact.event === 'update')
  // renderedYaml 在 invalid 预览里是 null（不是 undefined）——!= null 双杀。
  const diff = state.yaml != null && preview?.renderedYaml != null
    ? diffLines(state.yaml, preview.renderedYaml) : undefined
  const diffChanged = diff?.some(line => line.kind !== 'same')
  return <div className="columns">
    <section><h2>{t('rows')}</h2><p className="path">{state.source}</p>
      {state.rows.length === 0 && <p>{t('empty')}</p>}
      <ul className="rows">{state.rows.map(row => { const fiber = row.fiberId ? fiberById.get(row.fiberId) : undefined; return <li key={row.id}><details><summary><i className={`cc-dot${row.enabled ? ` ${dotOf(fiber?.phase)}` : ''}`} aria-hidden="true" /><strong>{row.id}</strong> <span>{row.name}</span> <small>{t(row.enabled ? 'enabled' : 'disabled')} · {row.source}</small></summary><pre>{row.configYaml ?? '{}'}{'\n'}{row.fiberId}</pre></details></li> })}</ul>
      {Boolean(state.catalog?.length) && <>
        <h3>{t('catalog')}</h3>
        <ul className="cc-chips">{state.catalog!.map(name => <li key={name}>{name} · {t(mounted.has(name) ? 'mounted' : 'notMounted')}</li>)}</ul>
      </>}
      <details><summary>{t('rendered')}</summary><pre>{state.yaml}</pre></details>
      {updates.length > 0 && <details data-testid="update-facts"><summary>{t('updates')} ({updates.length})</summary>
        <ul className="cc-mini">{updates.slice(-30).reverse().map(fact => {
          const data = fact.data as { updateId?: string; phase?: string; failure?: string }
          return <li key={fact.seq}>#{fact.seq} <b>{data.phase ?? '?'}</b> {data.updateId}{data.failure ? ` — ${data.failure}` : ''}</li>
        })}</ul></details>}
    </section>
    <section><h2>{t('patch')}</h2>
      {error && <p role="alert" className="error">{t('error')}: {error}</p>}{notice && <p role="status">{notice}</p>}
      <details data-testid="patch-schema"><summary>{t('patch')}</summary><p>{t('schemaHint')}</p></details>
      <textarea aria-label="YAML patch" rows={12} value={yaml} onChange={event => edit(event.target.value)} spellCheck={false} />
      <div className="toolbar">
        <Button variant="outline" disabled={busy} onClick={() => { void act('patch/env') }}>{t('env')}</Button>
        <Button variant="outline" disabled={busy} onClick={() => { void act('patch/preview') }}>{t('preview')}</Button>
        <Button variant="primary" className="cc-btn-primary" disabled={!canApply} onClick={() => { void act('patch/apply') }}>{t('apply')}</Button></div>
      {envPreview && <div data-testid="env-preview" className="cc-patch-preview">
        {envPreview.error ? <p role="alert">{envPreview.error}</p> : <>
          {envPreview.variables.length > 0 && <ul>{envPreview.variables.map(variable => <li key={`${variable.name}:${variable.fallback ?? ''}`}>
            <b>{variable.name}</b> · {t(variable.isSet ? 'set' : 'unset')}
            {variable.fallback != null && <> · {t('fallback')}: {variable.fallback}</>}
            {variable.resolved != null && <> · {t('resolved')}: {variable.resolved}</>}
          </li>)}</ul>}
          {envPreview.resolvedYaml != null && <details><summary>{t('resolvedYaml')}</summary><pre>{envPreview.resolvedYaml}</pre></details>}
        </>}
      </div>}
      {preview && <div data-testid="patch-preview"><h3>{t(preview.valid ? 'valid' : 'invalid')}</h3>{preview.error && <p role="alert">{preview.error}</p>}<ul>{preview.rows.map(row => <li key={row.id}>{row.change} · {row.id} · {row.name}</li>)}</ul>
        {diff && <details open data-testid="patch-diff"><summary>{t('diff')}</summary>
          {diffChanged ? <pre>{diff.map((line, index) => <span key={index} className={`cc-diff-${line.kind}`}>{line.kind === 'add' ? '+' : line.kind === 'del' ? '-' : ' '} {line.text}{'\n'}</span>)}</pre>
            : <p>{t('noDiff')}</p>}
        </details>}
      </div>}
    </section>
  </div>
}
