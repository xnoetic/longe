import type { Context } from '@longe/cordis'
import {
  CONSOLE_PANELS, CONSOLE_STORE, useConsoleFacts, useConsoleState, useLocaleBind,
  type ConsoleIncident, type ConsolePanelProps,
} from '../../../client-cordis-console/src/client/shared.js'
import type { LocaleRuntime } from '../../../../../packages/client/locale/src/client/index.js'
import {
  boundaryAvailability, boundaryRowKey, boundaryStateBadge, evidenceAvailability, evidenceBoundaryStatus,
  evidenceEntryView, evidenceRowKey,
} from './boundary-view.js'

const NS = 'cordis.console.health'
export const inject = [CONSOLE_PANELS, CONSOLE_STORE, 'locale']

const en = {
  health: 'Health', composition: 'Composition', supervisor: 'Supervisor',
  revision: 'Revision', generation: 'Generation', registry: 'Registry gen',
  incidents: 'Lifecycle incidents', internalErrors: 'internal/error feed',
  noIncidents: 'No incidents', empty: 'No entries', loading: 'Reading live runtime…',
  disposalRequired: 'Disposal required: rebuild this composition before applying more changes.',
  lastUpdate: 'Last update', fiber: 'fiber', update: 'update', correlation: 'correlation',
  externalBoundaries: 'External boundaries', invocationEvidence: 'Invocation evidence',
  notObservable: 'Not observable', upgradeRequired: 'This projection version needs a newer console.',
  reason: 'reason', noneRegistered: 'No boundary projections registered.',
  mount: 'mount', activationGeneration: 'activation gen', connectionEpoch: 'connection epoch',
  contractVersion: 'contract', observedAt: 'observed', source: 'source', lastError: 'last error',
  unknown: 'unknown', historyNotRetained: 'History not retained by the authority.',
  noEvidence: 'No retained invocation evidence.',
  mayHaveExecuted: 'Remote may have executed.', staleEpoch: 'Stale epoch evidence (historical only)',
  unverifiedBoundary: 'Not correlated to a current boundary',
  executionCertainty: 'execution', deliveryStatus: 'delivery', businessOutcome: 'business',
  retryDisposition: 'retry disposition', queryEntry: 'query entry', cause: 'cause',
  attempt: 'attempt', observationSource: 'observation source', authority: 'authority',
  outcomeUnknown: 'Unknown outcome', completed: 'Completed',
  completedDeliveryFailed: 'Completed, delivery failed/unknown', notDispatched: 'Not dispatched',
  unknownCertainty: 'Unknown execution certainty',
}
const zh: typeof en = {
  health: '健康状态', composition: '组合', supervisor: '监督器',
  revision: '修订', generation: '代', registry: '注册表代',
  incidents: '生命周期事故', internalErrors: 'internal/error 事实流',
  noIncidents: '暂无事故', empty: '暂无条目', loading: '正在读取实际运行时…',
  disposalRequired: '需要处置：重建此组合后才能继续应用更改。',
  lastUpdate: '最近更新', fiber: 'fiber', update: '更新', correlation: '关联',
  externalBoundaries: '外部边界', invocationEvidence: '调用证据',
  notObservable: '不可观察', upgradeRequired: '此投影版本需要升级控制台。',
  reason: '原因', noneRegistered: '尚未注册边界投影。',
  mount: '挂载', activationGeneration: '激活代', connectionEpoch: '连接代次',
  contractVersion: '契约', observedAt: '观察于', source: '来源', lastError: '最近错误',
  unknown: '未知', historyNotRetained: '权威来源未保留历史。',
  noEvidence: '暂无可投影的调用证据。',
  mayHaveExecuted: '远端可能已执行。', staleEpoch: '旧代次证据（仅历史）',
  unverifiedBoundary: '未能关联当前边界',
  executionCertainty: '执行确定性', deliveryStatus: '交付', businessOutcome: '业务终态',
  retryDisposition: '重试裁决', queryEntry: '业务查询入口', cause: '原因摘要',
  attempt: '尝试', observationSource: '观察来源', authority: '事实权威',
  outcomeUnknown: '结果未知', completed: '已完成',
  completedDeliveryFailed: '已完成，交付失败或未知', notDispatched: '未派发',
  unknownCertainty: '执行确定性未知',
}

export function apply(ctx: Context): void {
  const panels = ctx[CONSOLE_PANELS]
  const locale = ctx.locale
  ctx.effect(() => locale.register(NS, 'en', en), `${NS}: en`)
  ctx.effect(() => locale.register(NS, 'zh', zh), `${NS}: zh`)
  ctx.effect(() => panels.register({
    key: 'health', order: 50, title: { en: en.health, zh: zh.health },
    component: (props: ConsolePanelProps) => <HealthPanel {...props} locale={locale} />,
  }), `${NS}: panel`)
}

const badgeOf = (severity: string) =>
  severity === 'critical' || severity === 'fatal' ? 'bad' : severity === 'warning' || severity === 'warn' ? 'warn' : 'ok'

/**
 * 健康面板：severity 汇总条（按 severity 分桶计数）、incident 列表
 * （store 已按 seq 去重归并）、`internal/error` 事实流——只有显式 contained
 * 通知会到这里，不是普通 dispatch 的默认语义。
 *
 * #1030 增量：外部边界只读投影与调用证据。注册表/证据来源缺席一律显示为
 * 不可观察，不显示为空集成功；Unknown 显示「远端可能已执行」，不提供重试
 * 按钮或任何会改变运行时状态的控件。
 */
function HealthPanel({ store, locale }: ConsolePanelProps & { locale: LocaleRuntime }) {
  const t = useLocaleBind(locale, NS)
  const state = useConsoleState(store)
  const facts = useConsoleFacts(store)
  if (!state) return <p>{t('loading')}</p>
  const incidents = state.supervisor?.incidents ?? []
  const severities = new Map<string, number>()
  for (const incident of incidents) severities.set(incident.severity, (severities.get(incident.severity) ?? 0) + 1)
  const internalErrors = facts.filter(fact => fact.event === 'internal-error').slice(-20)
  const boundaries = boundaryAvailability(state.boundary)
  const boundaryEntries = boundaries.usable ? state.boundary!.entries : []
  const evidence = evidenceAvailability(state.invocationEvidence)
  const evidenceEntries = evidence.usable ? state.invocationEvidence?.entries ?? [] : []
  return <div className="columns">
    <section><h2>{t('health')}</h2>
      <div className="cc-kv">
        <span>{t('composition')}</span><b>{state.health}</b>
        {state.supervisor && <><span>{t('supervisor')}</span><b>{state.supervisor.health}</b></>}
        <span>{t('revision')}</span><b>{state.revision}</b>
        <span>{t('generation')}</span><b>{state.generation}</b>
        <span>{t('registry')}</span><b>{state.registryGeneration}</b>
      </div>
      {state.disposalRequired && <p role="alert" className="error">{t('disposalRequired')}</p>}
      {state.lastUpdate && <p>{t('lastUpdate')}: {state.lastUpdate.outcome} · {state.lastUpdate.updateId} · rev {state.lastUpdate.revision} · {t('generation')} {state.lastUpdate.generation}{state.lastUpdate.failure && <> · {state.lastUpdate.failure}</>}</p>}
      {severities.size > 0 && <ul className="cc-chips">{[...severities.entries()].map(([severity, count]) =>
        <li key={severity}><span className={`cc-badge ${badgeOf(severity)}`}>{severity}</span> ×{count}</li>)}</ul>}
      <h3>{t('incidents')} ({incidents.length})</h3>
      {incidents.length === 0 ? <p>{t('noIncidents')}</p> : <ul className="rows">{incidents.map((incident: ConsoleIncident) =>
        <li key={incident.seq}><details>
          <summary><span className={`cc-badge ${badgeOf(incident.severity)}`}>{incident.severity}</span> <strong>{incident.source}</strong> <small>#{incident.seq} {incident.timestamp ?? ''}</small></summary>
          <p>{incident.summary}</p>
          <div className="cc-kv">
            <span>recoverability</span><b>{incident.recoverability}</b>
            <span>requiredAction</span><b>{incident.requiredAction}</b>
            {incident.fiberId && <><span>{t('fiber')}</span><b>{incident.fiberId}{incident.fiberGeneration != null ? ` gen ${incident.fiberGeneration}` : ''}</b></>}
            {incident.serviceId && <><span>service</span><b>{incident.serviceId}{incident.serviceGeneration != null ? ` gen ${incident.serviceGeneration}` : ''}</b></>}
            {incident.packageId && <><span>package</span><b>{incident.packageId}{incident.packageGeneration != null ? ` gen ${incident.packageGeneration}` : ''}</b></>}
            {incident.artifactId && <><span>artifact</span><b>{incident.artifactId}{incident.artifactGeneration != null ? ` gen ${incident.artifactGeneration}` : ''}</b></>}
            {incident.updateId && <><span>{t('update')}</span><b>{incident.updateId}</b></>}
            {incident.correlationId && <><span>{t('correlation')}</span><b>{incident.correlationId}</b></>}
          </div>
        </details></li>)}</ul>}
    </section>
    <section><h2>{t('internalErrors')}</h2>
      {internalErrors.length === 0 ? <p>{t('empty')}</p> : <ul className="cc-mini">{internalErrors.map(fact =>
        <li key={fact.seq}>#{fact.seq} · {JSON.stringify(fact.data)}</li>)}</ul>}
      <h2>{t('externalBoundaries')}</h2>
      {boundaries.upgradeRequired
        ? <p role="alert" className="error">{t('upgradeRequired')}</p>
        : !boundaries.usable
          ? <p><span className="cc-badge muted">{t('notObservable')}</span> {t('reason')}: {boundaries.reason}</p>
          : boundaryEntries.length === 0
            ? <p>{t('noneRegistered')}</p>
            : <ul className="rows">{boundaryEntries.map((entry, index) =>
              <li key={boundaryRowKey(entry, index)}>
                <span className={`cc-badge ${boundaryStateBadge(entry.state)}`}>{entry.state}</span>{' '}
                <strong>{entry.adapterKind}</strong> · <code>{entry.instanceId}</code>
                <div className="cc-kv">
                  <span>{t('mount')}</span><b>{entry.mountId ?? t('unknown')}</b>
                  <span>{t('activationGeneration')}</span><b>{entry.activationGeneration ?? t('unknown')}</b>
                  <span>{t('connectionEpoch')}</span><b>{entry.connectionEpoch ?? t('unknown')}</b>
                  <span>{t('contractVersion')}</span><b>{entry.contractVersion ?? t('unknown')}</b>
                  <span>{t('observedAt')}</span><b>{entry.observedAt}</b>
                  <span>{t('source')}</span><b>{entry.source}</b>
                  {entry.lastErrorCode && <><span>{t('lastError')}</span><b>{entry.lastErrorCode}</b></>}
                </div>
              </li>)}</ul>}
      <h2>{t('invocationEvidence')}</h2>
      {evidence.upgradeRequired
        ? <p role="alert" className="error">{t('upgradeRequired')}</p>
        : !evidence.usable
          ? <p><span className="cc-badge muted">{t('notObservable')}</span> {t('reason')}: {evidence.reason}{!evidence.historyRetained && <> · {t('historyNotRetained')}</>}</p>
          : !evidence.historyRetained
            ? <p>{t('historyNotRetained')}</p>
            : evidenceEntries.length === 0
              ? <p>{t('noEvidence')}</p>
              : <ul className="rows">{state.invocationEvidence?.authority && <li><span className="cc-badge muted">{t('authority')}</span> <code>{state.invocationEvidence.authority}</code></li>}{evidenceEntries.map((entry, index) => {
                const view = evidenceEntryView(entry)
                const link = evidenceBoundaryStatus(entry, boundaryEntries)
                return <li key={evidenceRowKey(entry, index)}>
                  <span className={`cc-badge ${view.badge}`}>{t(view.disposition)}</span>{' '}
                  <code>{entry.operationId}</code>
                  {view.mayHaveExecuted && <small> · {t('mayHaveExecuted')}</small>}
                  {link === 'stale-epoch' && <small> · <span className="cc-badge muted">{t('staleEpoch')}</span></small>}
                  {link === 'unverified' && <small> · <span className="cc-badge muted">{t('unverifiedBoundary')}</span></small>}
                  <div className="cc-kv">
                    <span>{t('attempt')}</span><b>{entry.attempt}</b>
                    <span>{t('executionCertainty')}</span><b>{entry.executionCertainty}</b>
                    <span>{t('deliveryStatus')}</span><b>{entry.deliveryStatus}</b>
                    <span>{t('businessOutcome')}</span><b>{entry.businessOutcome ?? t('unknown')}</b>
                    <span>{t('retryDisposition')}</span><b>{entry.retryDisposition}</b>
                    <span>{t('observationSource')}</span><b>{entry.observationSource ?? t('unknown')}</b>
                    {entry.queryEntry && <><span>{t('queryEntry')}</span><b>{entry.queryEntry}</b></>}
                    {entry.cause && <><span>{t('cause')}</span><b>{entry.cause}</b></>}
                    <span>{t('observedAt')}</span><b>{entry.observedAt}</b>
                  </div>
                </li>
              })}</ul>}
    </section>
  </div>
}
