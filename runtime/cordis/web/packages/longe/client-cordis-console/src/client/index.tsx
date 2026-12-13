import type { Context } from '@longe/cordis'
import { useEffect, useRef, useState, useSyncExternalStore, type ComponentType, type ReactNode } from 'react'
import { Button } from '@longe/client-ui-primitives'
import * as renderer from '../../../../../packages/client/ui-renderer/src/client/index.js'
import { ThemeRuntime, type ThemeSettings } from '../../../../../packages/client/ui-theme/src/client/index.js'
import { installThemeStyles } from '../../../../../packages/client/ui-theme/src/client/styles.js'
import { LocaleRuntime } from '../../../../../packages/client/locale/src/client/index.js'
import { ThemePresenter } from '../../../../../packages/client/ui-layout/src/client/theme-presenter.js'
import { preferenceScope } from './preferences.js'
import { installModuleStyles } from './scoped-styles.js'
import { createConsoleStore } from './store.js'
import { createPanelRegistry } from './panels.js'
import { CONSOLE_PANELS, CONSOLE_STORE, type ConsolePanelProps, type ConsolePanelRegistry, type ConsoleStore } from './shared.js'
import { PackagesPanel } from './packages-panel.js'
import consoleCss from './console.css?inline'

export const inject: string[] = []
const en = {
  title: 'Cordis console', subtitle: 'Live composition · plugin engineering', refresh: 'Refresh',
  packages: 'Packages', loading: 'Reading live runtime…', error: 'Operation failed', empty: 'No entries',
  enabled: 'Enabled', disabled: 'Disabled',
  preferences: 'Console preferences are stored in this browser, separately from chat settings.',
  health: 'Health', revision: 'Revision', lastUpdate: 'Last update',
  disposalRequired: 'Disposal required: rebuild this composition before applying more changes.',
  fiberN: 'fibers', serviceN: 'services', failedN: 'failed', pendingN: 'pending',
  connecting: 'connecting', live: 'live', reconnecting: 'reconnecting', resyncing: 'resyncing',
  state: 'State', version: 'Version', settled: 'Operation settled',
  source: 'C# source', plugin: 'Plugin ID',
  define: 'Define version', run: 'Run', stop: 'Stop', rollback: 'Rollback', remove: 'Remove definition',
  lab: 'Package lab', template: 'Template',
  'tpl.hello': 'hello — activate / dispose', 'tpl.provider': 'provider — shared marker service',
  'tpl.listener': 'listener — event echo', 'tpl.pending': 'pending — inject-gated consumer',
  'tpl.waterfall': 'waterfall — middleware next()', 'tpl.timer': 'timer — periodic heartbeat',
  history: 'Versions', current: 'current', view: 'View', editVersion: 'Edit', runVersion: 'Run this',
  retired: 'Retired assemblies', retained: 'retained', reclaimed: 'reclaimed',
  overGrace: 'over grace', overLimit: 'over limit',
  faultedCopy: 'Faulted never auto-restarts — dispose this package and define a new version to rebuild.',
  assemblies: 'Script-visible assemblies',
}
const zh: typeof en = {
  title: 'Cordis 控制台', subtitle: '实时组合 · 插件工程', refresh: '刷新',
  packages: '动态包', loading: '正在读取实际运行时…', error: '操作失败', empty: '暂无条目',
  enabled: '已启用', disabled: '已禁用',
  preferences: '控制台偏好保存在当前浏览器，与聊天设置分开。',
  health: '健康状态', revision: '修订', lastUpdate: '最近更新',
  disposalRequired: '需要处置：重建此组合后才能继续应用更改。',
  fiberN: 'fiber', serviceN: '服务', failedN: '失败', pendingN: '待激活',
  connecting: '连接中', live: '实时', reconnecting: '重连中', resyncing: '重同步',
  state: '状态', version: '版本', settled: '操作已收敛',
  source: 'C# 源码', plugin: '插件 ID',
  define: '定义版本', run: '运行', stop: '停止', rollback: '回滚', remove: '删除定义',
  lab: '动态包实验台', template: '模板',
  'tpl.hello': 'hello — 激活/回收', 'tpl.provider': 'provider — 共享标记服务',
  'tpl.listener': 'listener — 事件回声', 'tpl.pending': 'pending — inject 门控消费者',
  'tpl.waterfall': 'waterfall — 中间件 next()', 'tpl.timer': 'timer — 周期心跳',
  history: '版本', current: '当前', view: '查看', editVersion: '载入', runVersion: '运行此版',
  retired: '已退役程序集', retained: '仍驻留', reclaimed: '已回收',
  overGrace: '超宽限', overLimit: '超容量',
  faultedCopy: 'faulted 永不自动重启——只能处置此包后定义新版本重建。',
  assemblies: '脚本可见程序集',
}
type Key = keyof typeof en

/* 顶栏图案控件的自绘图标：纯线条平色，与打印稿语言一致。 */
const iconProps = { width: 15, height: 15, viewBox: '0 0 24 24', fill: 'none', stroke: 'currentColor', strokeWidth: 1.8, strokeLinecap: 'round', strokeLinejoin: 'round' } as const
const ICON_CONTRAST = <svg {...iconProps} aria-hidden="true"><circle cx="12" cy="12" r="9" /><path d="M12 3a9 9 0 0 1 0 18z" fill="currentColor" stroke="none" /></svg>
const ICON_SUN = <svg {...iconProps} aria-hidden="true"><circle cx="12" cy="12" r="4.5" /><path d="M12 2.5v2M12 19.5v2M4.6 4.6l1.5 1.5M17.9 17.9l1.5 1.5M2.5 12h2M19.5 12h2M4.6 19.4l1.5-1.5M17.9 6.1l1.5-1.5" /></svg>
const ICON_MOON = <svg {...iconProps} aria-hidden="true"><path d="M20.5 13.2A8.5 8.5 0 1 1 10.8 3.5a7 7 0 0 0 9.7 9.7z" /></svg>
const ICON_GLOBE = <svg {...iconProps} aria-hidden="true"><circle cx="12" cy="12" r="9" /><path d="M3 12h18" /><path d="M12 3c2.8 2.7 4.2 5.7 4.2 9s-1.4 6.3-4.2 9c-2.8-2.7-4.2-5.7-4.2-9s1.4-6.3 4.2-9z" /></svg>
const ICON_TILE_A = <svg {...iconProps} aria-hidden="true"><rect x="3.5" y="4" width="17" height="16" rx="3" /><text x="12" y="16" textAnchor="middle" fontSize="11" fill="currentColor" stroke="none" style={{ fontFamily: 'ui-monospace, SFMono-Regular, Menlo, monospace' }}>A</text></svg>
const ICON_TILE_ZH = <svg {...iconProps} aria-hidden="true"><rect x="3.5" y="4" width="17" height="16" rx="3" /><text x="12" y="16" textAnchor="middle" fontSize="10.5" fill="currentColor" stroke="none" style={{ fontFamily: 'ui-monospace, SFMono-Regular, Menlo, monospace' }}>文</text></svg>
const ICON_CARET = <svg width="8" height="5" viewBox="0 0 10 6" aria-hidden="true"><path d="M1 1l4 4 4-4" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" /></svg>

interface IconOption { value: string; text: string; icon: ReactNode }

/** 图案选择器：自绘触发钮与纸卡菜单；隐藏的精确原生 select 仍是值权威
 * （读屏与 getByLabel/selectOption 契约不变），菜单选值经派发 change 单一路径进 runtime。 */
function IconSelect({ nativeLabel, triggerLabel, value, options, onValue, triggerIcon }: {
  nativeLabel: string; triggerLabel: string; value: string; options: IconOption[]; onValue: (next: string) => void; triggerIcon: ReactNode
}) {
  const [open, setOpen] = useState(false)
  const rootRef = useRef<HTMLSpanElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const nativeRef = useRef<HTMLSelectElement>(null)
  useEffect(() => {
    if (!open) return
    const onPointerDown = (event: Event) => { if (!rootRef.current?.contains(event.target as Node)) setOpen(false) }
    const onKey = (event: KeyboardEvent) => { if (event.key === 'Escape') { setOpen(false); triggerRef.current?.focus() } }
    document.addEventListener('mousedown', onPointerDown)
    document.addEventListener('keydown', onKey)
    return () => { document.removeEventListener('mousedown', onPointerDown); document.removeEventListener('keydown', onKey) }
  }, [open])
  const pick = (next: string) => {
    const native = nativeRef.current
    if (native && native.value !== next) {
      native.value = next
      native.dispatchEvent(new Event('change', { bubbles: true }))
    }
    setOpen(false)
    triggerRef.current?.focus()
  }
  const moveFocus = (event: React.KeyboardEvent<HTMLButtonElement>, delta: number) => {
    const items = Array.from(rootRef.current?.querySelectorAll<HTMLButtonElement>('.cc-select-option') ?? [])
    const next = items[(items.indexOf(event.currentTarget) + delta + items.length) % items.length]
    next?.focus()
  }
  return <span className={`cc-select${open ? ' open' : ''}`} ref={rootRef}>
    <button type="button" ref={triggerRef} className="cc-select-trigger" aria-label={triggerLabel} title={triggerLabel}
      aria-haspopup="listbox" aria-expanded={open}
      onClick={() => setOpen(!open)}
      onKeyDown={event => { if (event.key === 'ArrowDown') { event.preventDefault(); setOpen(true) } }}>
      <span className="cc-select-glyph" aria-hidden="true">{triggerIcon}</span>{ICON_CARET}
    </button>
    {open && <span className="cc-select-menu" role="listbox">
      {options.map(option => <button key={option.value} type="button" role="option" aria-selected={option.value === value}
        className={`cc-select-option${option.value === value ? ' current' : ''}`}
        autoFocus={option.value === value}
        onClick={() => pick(option.value)}
        onKeyDown={event => {
          if (event.key === 'ArrowDown') { event.preventDefault(); moveFocus(event, 1) }
          if (event.key === 'ArrowUp') { event.preventDefault(); moveFocus(event, -1) }
        }}>
        <span className="cc-select-glyph" aria-hidden="true">{option.icon}</span>
        <span className="cc-select-text">{option.text}</span>
        {option.value === value && <i className="cc-check" aria-hidden="true" />}
      </button>)}
    </span>}
    <select ref={nativeRef} className="cc-select-native" aria-label={nativeLabel} tabIndex={-1}
      value={value} onChange={event => onValue(event.target.value)}>
      {options.map(option => <option key={option.value} value={option.value}>{option.text}</option>)}
    </select>
  </span>
}

/** 显式静态插件图：共享 renderer、theme、locale 实现；没有假的 remote/settings 服务。 */
export async function apply(ctx: Context): Promise<void> {
  await ctx.plugin(renderer)
  await ctx.inject(['slots'], scope => install(scope))
}

function install(ctx: Context): void {
  installModuleStyles(ctx)
  // renderer 的 root 固定读取 optional Session seat；控制台没有任何 Session，
  // 这里明确提供 absent binding（不是 fake Session 或 Remote 服务）。
  const absent = Object.freeze({ key: undefined, hooks: {}, keyedHooks: {}, props: {} })
  const absentSource = { getSnapshot: () => absent, subscribe: () => () => {} }
  ctx.slots.installScope('session', { current: absentSource, bindingSource: () => absentSource })
  ctx.effect(() => { const style = document.createElement('style'); style.textContent = consoleCss; document.head.append(style); return () => style.remove() }, 'console: owned stylesheet')
  installThemeStyles(ctx)
  const theme = new ThemeRuntime(ctx, preferenceScope<ThemeSettings>('cordis.console.theme', { preference: 'system', fontSize: 14 },
    value => ['light', 'dark', 'system'].includes(value.preference) && Number.isInteger(value.fontSize) && value.fontSize >= 12 && value.fontSize <= 17))
  const locale = new LocaleRuntime(ctx, preferenceScope('cordis.console.locale', { preference: navigator.language.startsWith('zh') ? 'zh' : 'en' },
    value => ['zh', 'en'].includes(value.preference)))
  ctx.provide('theme', theme)
  ctx.provide('locale', locale)
  ctx.slots.installLocale(locale)
  ctx.effect(() => locale.register('cordis.console', 'en', en), 'console: English dictionary')
  ctx.effect(() => locale.register('cordis.console', 'zh', zh), 'console: Chinese dictionary')
  // #194：面板契约。壳提供 store（SSE 游标 + 权威快照）与 panels（注册表）两个
  // 服务；各面板包 inject 它们后注册自己。内置 packages 面板走同一 registry。
  const store = createConsoleStore()
  const panels = createPanelRegistry()
  ctx.provide(CONSOLE_STORE, store)
  ctx.provide(CONSOLE_PANELS, panels)
  ctx.effect(() => { store.start(); return () => { store.dispose() } }, 'console: store lifecycle')
  ctx.effect(() => panels.register({
    key: 'packages', order: 40, title: { en: en.packages, zh: zh.packages },
    component: (props: ConsolePanelProps) => <PackagesPanel {...props} t={key => locale.bind('cordis.console')(key)} />,
  }), 'console: packages panel')
  const presenter = new ThemePresenter()
  presenter.apply(theme.getTheme())
  ctx.on('theme/change', snapshot => presenter.apply(snapshot))
  ctx.effect(() => () => presenter.dispose(), 'console: theme presenter')
  ctx.effect(() => ctx.slots.register({ name: 'root' }, () => <ConsolePanel theme={theme} locale={locale} store={store} panels={panels} />), 'console: root slot')
}

function ConsolePanel({ theme, locale, store, panels }: { theme: ThemeRuntime; locale: LocaleRuntime; store: ConsoleStore; panels: ConsolePanelRegistry }) {
  useSyncExternalStore(fn => locale.subscribe(fn), () => locale.getSnapshot())
  // store/panels 的 subscribe/getX 是普通闭包（无 this 依赖），直接传稳定引用。
  const state = useSyncExternalStore(store.subscribe, store.getState)
  const stream = useSyncExternalStore(store.subscribe, store.getStream)
  const registered = useSyncExternalStore(panels.subscribe, panels.list)
  const t = (key: Key) => locale.bind('cordis.console')(key)
  const [tab, setTab] = useState('composition')
  const activeLocale = locale.getLocale().active
  // theme runtime 不进 React 订阅：本地 state 是图案选择器的渲染真源，setTheme 是效果真源。
  const [themePref, setThemePref] = useState(() => theme.getTheme().preference)
  const active = registered.find(panel => panel.key === tab) ?? registered[0]
  const streamKey = stream.status === 'resync' ? 'resyncing' : stream.status
  return <main className="cordis-console" data-console-platform="ui-slots/ui-renderer/ui-primitives/ui-theme/locale">
    <div className="cc-backdrop" aria-hidden="true"><i className="cc-grid" /></div>
    <header className="cc-hero"><div className="cc-brand"><span className="cc-mark" aria-hidden="true" /><div><p className="eyebrow">CORDIS / RUNTIME</p><h1>{t('title')}</h1><p className="cc-sub">{t('subtitle')}</p></div></div>
      <div className="toolbar">
        <IconSelect nativeLabel="Theme" triggerLabel="Theme selector" value={themePref}
          onValue={next => { setThemePref(next as 'system' | 'light' | 'dark'); theme.setTheme(next) }}
          triggerIcon={ICON_CONTRAST}
          options={[
            { value: 'system', text: 'System', icon: ICON_CONTRAST },
            { value: 'light', text: 'Light', icon: ICON_SUN },
            { value: 'dark', text: 'Dark', icon: ICON_MOON },
          ]} />
        <IconSelect nativeLabel="Language" triggerLabel="Language selector" value={activeLocale}
          onValue={next => locale.setLocale(next)}
          triggerIcon={ICON_GLOBE}
          options={[
            { value: 'en', text: 'English', icon: ICON_TILE_A },
            { value: 'zh', text: '中文', icon: ICON_TILE_ZH },
          ]} />
        <Button variant="outline" className="cc-icon-btn" aria-label={t('refresh')} title={t('refresh')} onClick={() => { void store.refresh() }} icon={<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d="M21 12a9 9 0 1 1-2.64-6.36" /><path d="M21 3v6h-6" /></svg>} /></div></header>
    {state && <div className="cc-stats">
      <span className="cc-stat"><span className="cc-stat-label">{t('enabled')}</span><b>{state.rows.filter(row => row.enabled).length}/{state.rows.length}</b></span>
      <span className="cc-stat"><span className="cc-stat-label">{t('fiberN')}</span><b>{state.fibers.length}</b></span>
      <span className="cc-stat"><span className="cc-stat-label">{t('serviceN')}</span><b>{state.services.length}</b></span>
      {state.fibers.some(fiber => fiber.phase === 'failed') && <span className="cc-stat bad"><span className="cc-stat-label">{t('failedN')}</span><b>{state.fibers.filter(fiber => fiber.phase === 'failed').length}</b></span>}
      {state.fibers.some(fiber => fiber.phase !== 'active' && fiber.phase !== 'failed') && <span className="cc-stat warn"><span className="cc-stat-label">{t('pendingN')}</span><b>{state.fibers.filter(fiber => fiber.phase !== 'active' && fiber.phase !== 'failed').length}</b></span>}
      <span className={`cc-stat${stream.status === 'live' ? '' : ' warn'}`} data-testid="stream-status"><i className={`cc-dot${stream.status === 'live' ? ' ok' : ' warn'}`} aria-hidden="true" /><span className="cc-stat-label">{t(streamKey as Key)}</span></span>
    </div>}
    <nav aria-label="Console sections">{registered.map(panel => <Button key={panel.key} className="cc-tab" variant={active?.key === panel.key ? 'primary' : 'ghost'} aria-pressed={active?.key === panel.key} onClick={() => setTab(panel.key)}>{activeLocale === 'zh' ? panel.title.zh : panel.title.en}</Button>)}</nav>
    {stream.error && <p role="alert" className="error">{stream.error}</p>}
    {!state ? <p>{t('loading')}</p> : <>
      <section aria-label={t('health')} data-testid="runtime-health">
        <p>{t('health')}: <strong>{state.health}</strong> · {t('revision')}: {state.revision}{state.supervisor && <> · supervisor: <strong>{state.supervisor.health}</strong></>}</p>
        {state.disposalRequired && <p role="alert" className="error">{t('disposalRequired')}</p>}
        {state.lastUpdate && <p>{t('lastUpdate')}: {state.lastUpdate.outcome} · {state.lastUpdate.updateId}{state.lastUpdate.failure && <> · {state.lastUpdate.failure}</>}</p>}
      </section>
      {active && <ActiveBody panel={active} store={store} />}
    </>}<footer>{t('preferences')}</footer>
  </main>
}

/** 面板组件的恒等包装：JSX 需要大写组件位，`panel.component` 是注册表里的值。 */
function ActiveBody({ panel, store }: { panel: { component: ComponentType<ConsolePanelProps> }; store: ConsoleStore }) {
  const Body = panel.component
  return <Body store={store} />
}
