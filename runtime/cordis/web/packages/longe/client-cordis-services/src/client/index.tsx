import type { Context } from '@longe/cordis'
import type { ReactNode } from 'react'
import {
  CONSOLE_PANELS, CONSOLE_STORE, useConsoleState, useLocaleBind,
  type ConsolePanelProps, type ConsoleService,
} from '../../../client-cordis-console/src/client/shared.js'
import type { LocaleRuntime } from '../../../../../packages/client/locale/src/client/index.js'

const NS = 'cordis.console.services'
export const inject = [CONSOLE_PANELS, CONSOLE_STORE, 'locale']

const en = {
  services: 'Services', empty: 'No services', published: 'Published', reserved: 'Reserved',
  owner: 'owner', root: 'root', waiters: 'Waiters', noWaiters: 'no waiters',
  generation: 'gen', providedBy: 'provided by',
}
const zh: typeof en = {
  services: '服务', empty: '暂无服务', published: '已发布', reserved: '已保留',
  owner: '提供者', root: '根', waiters: '等待方', noWaiters: '无等待方',
  generation: '代', providedBy: '提供者',
}

export function apply(ctx: Context): void {
  const panels = ctx[CONSOLE_PANELS]
  const locale = ctx.locale
  ctx.effect(() => locale.register(NS, 'en', en), `${NS}: en`)
  ctx.effect(() => locale.register(NS, 'zh', zh), `${NS}: zh`)
  ctx.effect(() => panels.register({
    key: 'services', order: 30, title: { en: en.services, zh: zh.services },
    component: (props: ConsolePanelProps) => <ServicesPanel {...props} locale={locale} />,
  }), `${NS}: panel`)
}

/**
 * 服务面板：按 owner fiber 分层的键图。published 与 reserved（注册了但当前未发布）
 * 分层列出；每个键的等待方由 fiber.missing 推导——不是推测，waiters 就是
 * inject 里声明了该 key 且未满足的 fiber。
 */
function ServicesPanel({ store, locale }: ConsolePanelProps & { locale: LocaleRuntime }) {
  const t = useLocaleBind(locale, NS)
  const state = useConsoleState(store)
  if (!state) return <p>{t('empty')}</p>
  const waitersOf = (key: string) => state.fibers.filter(fiber => fiber.missing.includes(key))
  const byOwner = (list: ConsoleService[]) => {
    const map = new Map<string | null, ConsoleService[]>()
    for (const service of list) {
      const owned = map.get(service.ownerFiberId) ?? []
      owned.push(service)
      map.set(service.ownerFiberId, owned)
    }
    return [...map.entries()]
  }
  const row = (service: ConsoleService) => {
    const waiters = waitersOf(service.key)
    return <li key={`${service.key}@${service.ownerFiberId ?? 'root'}:${service.generation}`}>
      <strong>{service.key}</strong>{' '}
      <span className={`cc-badge ${service.published ? 'ok' : 'warn'}`}>{t(service.published ? 'published' : 'reserved')}</span>{' '}
      <small>{t('generation')} {service.generation}</small>
      <p>{t('waiters')}: {waiters.length === 0 ? t('noWaiters') : waiters.map(fiber => fiber.fiberId).join(', ')}</p>
    </li>
  }
  const group = ([owner, services]: [string | null, ConsoleService[]]): ReactNode =>
    <li key={owner ?? 'root'}><details open>
      <summary><strong>{t('providedBy')}</strong> <span>{owner ?? t('root')}</span> <small>{services.length}</small></summary>
      <ul className="cc-mini">{services.map(row)}</ul>
    </details></li>
  const published = byOwner(state.services.filter(service => service.published))
  const reserved = byOwner(state.services.filter(service => !service.published))
  return <div className="columns">
    <section><h2>{t('published')}</h2>
      {published.length === 0 ? <p>{t('empty')}</p> : <ul className="rows">{published.map(group)}</ul>}
    </section>
    <section><h2>{t('reserved')}</h2>
      {reserved.length === 0 ? <p>{t('empty')}</p> : <ul className="rows">{reserved.map(group)}</ul>}
    </section>
  </div>
}
