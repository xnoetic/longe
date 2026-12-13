import { useCallback, useEffect, useState } from 'react'
import type { Context } from '@longe/cordis'
import { Button } from '@longe/client-ui-primitives'
import {
  CONSOLE_PANELS, CONSOLE_STORE, useLocaleBind,
  type ConsolePanelProps, type ConsoleScenario, type ConsoleScenarioReport,
} from '../../../client-cordis-console/src/client/shared.js'
import type { LocaleRuntime } from '../../../../../packages/client/locale/src/client/index.js'

const NS = 'cordis.console.scenarios'
export const inject = [CONSOLE_PANELS, CONSOLE_STORE, 'locale']

const en = {
  scenarios: 'Scenarios', loading: 'Reading built-in scenarios…',
  run: 'Run', running: 'Running…', refresh: 'Refresh',
  outcome: 'outcome', duration: 'duration', steps: 'Steps', evidence: 'Evidence ledger',
  export: 'Export JSON', scratch: 'runs on a scratch Context — the live composition is untouched',
  'outcome.pass': 'pass', 'outcome.fail': 'fail', 'outcome.error': 'error',
}
const zh: typeof en = {
  scenarios: '场景', loading: '正在读取内置场景…',
  run: '运行', running: '运行中…', refresh: '刷新',
  outcome: '结果', duration: '耗时', steps: '步骤', evidence: '证据 ledger',
  export: '导出 JSON', scratch: '在独立 scratch Context 上运行——不触碰实际组合',
  'outcome.pass': '通过', 'outcome.fail': '失败', 'outcome.error': '错误',
}

export function apply(ctx: Context): void {
  const panels = ctx[CONSOLE_PANELS]
  const locale = ctx.locale
  ctx.effect(() => locale.register(NS, 'en', en), `${NS}: en`)
  ctx.effect(() => locale.register(NS, 'zh', zh), `${NS}: zh`)
  ctx.effect(() => panels.register({
    key: 'scenarios', order: 38, title: { en: en.scenarios, zh: zh.scenarios },
    component: (props: ConsolePanelProps) => <ScenariosPanel {...props} locale={locale} />,
  }), `${NS}: panel`)
}

/** 场景运行器面板（#196）：内置脚本一键运行，步序 + 证据 ledger 可导出。 */
function ScenariosPanel({ store, locale }: ConsolePanelProps & { locale: LocaleRuntime }) {
  const t = useLocaleBind(locale, NS)
  const [scenarios, setScenarios] = useState<ConsoleScenario[] | undefined>()
  const [reports, setReports] = useState<Record<string, ConsoleScenarioReport>>({})
  const [busyId, setBusyId] = useState('')
  const [error, setError] = useState('')

  const refresh = useCallback(async () => {
    try {
      const list = await store.call<{ scenarios: ConsoleScenario[] }>('scenarios/list', {})
      setScenarios(list.scenarios)
      setError('')
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : String(failure))
    }
  }, [store])
  useEffect(() => { void refresh() }, [refresh])

  const run = (id: string) => {
    setBusyId(id); setError('')
    void store.call<ConsoleScenarioReport>('scenarios/run', { id })
      .then(report => setReports(previous => ({ ...previous, [id]: report })))
      .catch((failure: unknown) => setError(failure instanceof Error ? failure.message : String(failure)))
      .finally(() => setBusyId(''))
  }

  const exportEvidence = (report: ConsoleScenarioReport) => {
    const blob = new Blob([JSON.stringify(report, null, 2)], { type: 'application/json' })
    const link = document.createElement('a')
    link.href = URL.createObjectURL(blob)
    link.download = `cordis-scenario-${report.id}-${Date.now()}.json`
    link.click()
    URL.revokeObjectURL(link.href)
  }

  if (!scenarios) return <p>{t('loading')}</p>
  return <section data-testid="scenarios-panel"><h2>{t('scenarios')}</h2>
    <div className="cc-kv">
      <Button variant="outline" onClick={() => { void refresh() }}>{t('refresh')}</Button>
      <span className="cc-hint">{t('scratch')}</span>
    </div>
    {error && <p role="alert" className="error">{error}</p>}
    <ul className="rows">
      {scenarios.map(scenario => {
        const report = reports[scenario.id]
        return <li key={scenario.id} data-testid={`scenario-${scenario.id}`}>
          <div className="cc-kv">
            <b>{scenario.title}</b>
            <Button variant="primary" className="cc-btn-primary" disabled={busyId !== ''}
              onClick={() => run(scenario.id)}>{busyId === scenario.id ? t('running') : t('run')}</Button>
            {report && <span className={`cc-badge${report.outcome === 'pass' ? ' ok' : ' bad'}`} data-testid={`scenario-${scenario.id}-outcome`}>
              {t(`outcome.${report.outcome}`)}</span>}
            {report && <span>{t('duration')}: <b>{report.durationMs}ms</b></span>}
          </div>
          <p className="cc-hint">{scenario.summary}</p>
          {report && <>
            <ol className="cc-mini" data-testid={`scenario-${scenario.id}-steps`}>
              {report.steps.map(step =>
                <li key={step.seq} className={step.label.startsWith('FAIL') || step.label.startsWith('ERROR') ? 'error' : ''}>
                  <b>{step.label}</b> — {step.detail}
                </li>)}
            </ol>
            {report.evidence !== null && <details>
              <summary>{t('evidence')}</summary>
              <pre className="cc-mini">{JSON.stringify(report.evidence, null, 2)}</pre>
              <Button variant="ghost" onClick={() => exportEvidence(report)}>{t('export')}</Button>
            </details>}
          </>}
        </li>
      })}
    </ul>
  </section>
}
