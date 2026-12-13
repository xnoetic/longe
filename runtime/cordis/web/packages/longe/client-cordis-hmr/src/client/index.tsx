import type { Context } from '@longe/cordis'
import {
  CONSOLE_PANELS, CONSOLE_STORE, useConsoleFacts, useConsoleState,
  useLocaleBind, type ConsolePanelProps,
} from '../../../client-cordis-console/src/client/shared.js'
import type { LocaleRuntime } from '../../../../../packages/client/locale/src/client/index.js'

const NS = 'cordis.console.hmr'
export const inject = [CONSOLE_PANELS, CONSOLE_STORE, 'locale']

const en = {
  hmr: 'Hot reload', loading: 'Reading live runtime…', empty: 'No watched files',
  absent: 'This host was not started with --watch — no hot-reload watcher is mounted.',
  converged: 'converged', rescanning: 'rescanning', faulted: 'faulted', running: 'watching',
  stopped: 'not running', files: 'Watched files', timeline: 'Reload outcomes',
  pendingFiles: 'pending files', pendingCleanups: 'pending cleanups', grace: 'retention grace',
  generation: 'gen', file: 'file', outcome: 'outcome', at: 'at',
  faultedCopy: 'A faulted watcher never auto-restarts — stop the host, fix the failing file, and start it again.',
  retired: 'Retired script assemblies', retained: 'retained', reclaimed: 'reclaimed',
  overGrace: 'over grace', overLimit: 'over limit',
  'outcome.mounted': 'mounted', 'outcome.unmounted': 'unmounted',
  'outcome.read-failed': 'read-failed', 'outcome.compile-failed': 'compile-failed',
  'outcome.apply-failed': 'apply-failed', 'outcome.restored-last-good': 'restored-last-good',
  'outcome.unknown': 'unknown',
}
const zh: typeof en = {
  hmr: '热重载', loading: '正在读取实际运行时…', empty: '没有监视中的文件',
  absent: '该宿主未以 --watch 启动——没有挂载热重载 watcher。',
  converged: '已收敛', rescanning: '重扫中', faulted: '已故障', running: '监视中',
  stopped: '未运行', files: '监视文件', timeline: '重载结果',
  pendingFiles: '待处理文件', pendingCleanups: '待清理', grace: '保留宽限',
  generation: '代', file: '文件', outcome: '结果', at: '于',
  faultedCopy: 'faulted 的 watcher 永不自动重启——停掉宿主、修好失败文件后重新启动。',
  retired: '已退役脚本程序集', retained: '仍驻留', reclaimed: '已回收',
  overGrace: '超宽限', overLimit: '超容量',
  'outcome.mounted': '已挂载', 'outcome.unmounted': '已卸载',
  'outcome.read-failed': '读取失败', 'outcome.compile-failed': '编译失败',
  'outcome.apply-failed': '应用失败', 'outcome.restored-last-good': '已恢复 last-good',
  'outcome.unknown': '未知',
}

export function apply(ctx: Context): void {
  const panels = ctx[CONSOLE_PANELS]
  const locale = ctx.locale
  ctx.effect(() => locale.register(NS, 'en', en), `${NS}: en`)
  ctx.effect(() => locale.register(NS, 'zh', zh), `${NS}: zh`)
  ctx.effect(() => panels.register({
    key: 'hmr', order: 35, title: { en: en.hmr, zh: zh.hmr },
    component: (props: ConsolePanelProps) => <HmrPanel {...props} locale={locale} />,
  }), `${NS}: panel`)
}

const base = (path: string) => path.split('/').pop() ?? path
const outcomeKey = (outcome: string) => `outcome.${outcome}`

/** hmr 面板（#195）：state.hmr 的 detached 快照 + hmr 事实时间线 + watcher 名下的退役 ALC。 */
function HmrPanel({ store, locale }: ConsolePanelProps & { locale: LocaleRuntime }) {
  const t = useLocaleBind(locale, NS)
  const state = useConsoleState(store)
  const facts = useConsoleFacts(store)
  if (!state) return <p>{t('loading')}</p>
  const hmr = state.hmr
  if (!hmr) return <section><h2>{t('hmr')}</h2><p>{t('absent')}</p></section>

  const hmrFacts = facts.filter(fact => fact.event === 'hmr')
  // 每文件的最近一次结果（失败诊断的来源）；事实按 seq 升序，取末条。
  const latest = new Map<string, { outcome: string; failure?: string; generation?: number }>()
  for (const fact of hmrFacts) {
    const data = fact.data as { file?: string; outcome?: string; failure?: string; generation?: number }
    if (typeof data.file === 'string') {
      const entry: { outcome: string; failure?: string; generation?: number } = { outcome: data.outcome ?? 'unknown' }
      if (data.failure !== undefined) entry.failure = data.failure
      if (data.generation !== undefined) entry.generation = data.generation
      latest.set(data.file, entry)
    }
  }
  const failed = (outcome?: string) => outcome === 'compile-failed' || outcome === 'apply-failed' || outcome === 'read-failed'

  return <section data-testid="hmr-panel"><h2>{t('hmr')}</h2>
    <div className="cc-kv">
      <span><i className={`cc-dot${hmr.faulted ? ' bad' : hmr.running ? ' ok' : ''}`} aria-hidden="true" /> <b>{t(hmr.faulted ? 'faulted' : hmr.running ? 'running' : 'stopped')}</b></span>
      <span className={`cc-badge${hmr.converged ? ' ok' : ' warn'}`}>{t(hmr.converged ? 'converged' : 'rescanning')}</span>
      <span>{t('pendingFiles')}: <b>{hmr.pendingFiles}</b></span>
      <span>{t('pendingCleanups')}: <b>{hmr.pendingCleanups}</b></span>
      <span>{t('grace')}: <b>{Math.round(hmr.retentionGraceMilliseconds / 1000)}s</b></span>
    </div>
    {hmr.faulted && <p role="alert" className="error">{t('faultedCopy')}{hmr.fault ? ` — ${hmr.fault}` : ''}</p>}

    <h3>{t('files')}</h3>
    {hmr.files.length === 0 ? <p>{t('empty')}</p> : <ul className="rows">
      {hmr.files.map(file => {
        const last = latest.get(file.file)
        return <li key={file.file} data-testid={`hmr-file-${base(file.file)}`}>
          <div className="cc-kv">
            <span><i className={`cc-dot${failed(last?.outcome) ? ' bad' : file.active ? ' ok' : ''}`} aria-hidden="true" /> <b>{base(file.file)}</b></span>
            <span>{t('generation')} <b>{file.generation}</b></span>
            {last && <span className={`cc-badge${failed(last.outcome) ? ' bad' : last.outcome === 'restored-last-good' ? ' warn' : ' ok'}`}>{t(outcomeKey(last.outcome))}</span>}
          </div>
          <span className="path">{file.file}</span>
          {last?.failure && <p className="error">{last.failure}</p>}
        </li>
      })}
    </ul>}

    {hmrFacts.length > 0 && <details open><summary>{t('timeline')} ({hmrFacts.length})</summary>
      <ul className="cc-mini">{hmrFacts.slice(-40).reverse().map(fact => {
        const data = fact.data as { file?: string; outcome?: string }
        return <li key={fact.seq}>#{fact.seq} <b>{t(outcomeKey(data.outcome ?? 'unknown'))}</b> {data.file ? base(data.file) : ''}</li>
      })}</ul></details>}

    {state.retired.some(artifact => artifact.owner === 'hmr') && <>
      <h3>{t('retired')}</h3>
      <ul className="cc-mini">{state.retired.filter(artifact => artifact.owner === 'hmr').map((artifact, index) =>
        <li key={`${artifact.source}:${artifact.generation}:${index}`}>
          <b>{base(artifact.source)}</b> {t('generation')} {artifact.generation} · {artifact.retiredAt}
          {' '}<span className={`cc-badge${artifact.retained ? artifact.overGrace ? ' bad' : ' warn' : ' ok'}`}>
            {artifact.retained ? artifact.overGrace ? t('overGrace') : t('retained') : t('reclaimed')}</span>
          {artifact.retentionLimitExceeded && <span className="cc-badge warn">{t('overLimit')}</span>}
        </li>)}</ul>
    </>}
  </section>
}
