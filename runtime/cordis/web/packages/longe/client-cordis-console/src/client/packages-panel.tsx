import { useEffect, useRef, useState } from 'react'
import { EditorView, basicSetup } from 'codemirror'
import { StreamLanguage } from '@codemirror/language'
import { csharp } from '@codemirror/legacy-modes/mode/clike'
import { lintGutter, setDiagnostics, type Diagnostic } from '@codemirror/lint'
import { Button, Input } from '@longe/client-ui-primitives'
import {
  useConsoleState,
  type ConsolePackage, type ConsolePanelProps, type ConsolePackageVersion,
} from './shared.js'

/* ── 源码模板（#195）：脚本契约 = 恰好一个 public 非抽象 IPlugin 实现、无参构造。
   跨包服务/注入只用 BCL 类型键——脚本 ALC 私有类型跨不过共享身份边界。 ── */

const TEMPLATE_HELLO = `public sealed class HelloPlugin : Cordis.Plugin
{
    protected override void Apply(Cordis.Context context)
    {
        var log = context.Get<Cordis.Console.IConsoleLog>();
        log?.Write("hello", "activated");
        context.Effect(() => log?.Write("hello", "disposed"));
    }
}`

const TEMPLATE_PROVIDER = `// 提供一个 BCL 类型键的标记服务（脚本私有类型跨不过共享身份边界）。
// 配合 pending 模板：它注入 System.Random，本包运行后被激活。
public sealed class MarkerProviderPlugin : Cordis.Plugin
{
    protected override void Apply(Cordis.Context context)
    {
        var log = context.Get<Cordis.Console.IConsoleLog>();
        context.Provide(new System.Random(42));
        log?.Write("provider", "provided System.Random marker");
        context.Effect(() => log?.Write("provider", "marker withdrawn — pending consumers recycle"));
    }
}`

const TEMPLATE_LISTENER = `public sealed class EchoListenerPlugin : Cordis.Plugin
{
    protected override void Apply(Cordis.Context context)
    {
        var log = context.Get<Cordis.Console.IConsoleLog>();
        context.On<string>("playground/echo",
            message => log?.Write("listener", $"echo: {message}"));
        _ = context.EmitAsync("playground/echo", "hello from listener");
    }
}`

const TEMPLATE_PENDING = `// inject 门控：System.Random 服务缺席时保持 pending；provider 模板
// 提供的 exact 服务出现时激活，消失时回收 scope 并回到 pending。
public sealed class PendingConsumerPlugin : Cordis.Plugin
{
    protected override void Apply(Cordis.Context context)
    {
        var log = context.Get<Cordis.Console.IConsoleLog>();
        context.Inject(new[] { typeof(System.Random) }, inner =>
        {
            var random = inner.Get<System.Random>();
            log?.Write("pending", $"Random appeared — rolled {random?.Next(100)}");
        });
        log?.Write("pending", "waiting for System.Random service…");
    }
}`

const TEMPLATE_WATERFALL = `// waterfall 中间件：listener 嵌套在 terminal 外层，显式 await next()
// 才进入后续 listener 与 terminal——longe 语义。
public sealed class WaterfallPlugin : Cordis.Plugin
{
    protected override void Apply(Cordis.Context context)
    {
        var log = context.Get<Cordis.Console.IConsoleLog>();
        context.OnWaterfall<string, string>("playground/transform", async (input, next) =>
        {
            var inner = await next();
            log?.Write("waterfall", $"middleware saw '{input}' -> '{inner}'");
            return inner + " [+middleware]";
        });
        _ = Probe(context, log);
    }

    private static async System.Threading.Tasks.Task Probe(
        Cordis.Context context, Cordis.Console.IConsoleLog? log)
    {
        var result = await context.WaterfallAsync<string>(
            "playground/transform",
            () => new System.Threading.Tasks.ValueTask<string>("terminal"),
            "seed");
        log?.Write("waterfall", $"pipeline returned '{result}'");
    }
}`

const TEMPLATE_TIMER = `// 长驻效果：PeriodicTimer 心跳写日志，effect disposer 负责取消与回收。
public sealed class HeartbeatTimerPlugin : Cordis.Plugin
{
    protected override void Apply(Cordis.Context context)
    {
        var log = context.Get<Cordis.Console.IConsoleLog>();
        var cts = new System.Threading.CancellationTokenSource();
        context.Effect(() => { cts.Cancel(); cts.Dispose(); });
        _ = Tick(log, cts.Token);
    }

    private static async System.Threading.Tasks.Task Tick(
        Cordis.Console.IConsoleLog? log, System.Threading.CancellationToken cancellation)
    {
        using var timer = new System.Threading.PeriodicTimer(System.TimeSpan.FromSeconds(3));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellation))
            {
                log?.Write("timer", $"beat {System.DateTimeOffset.UtcNow:HH:mm:ss}");
            }
        }
        catch (System.OperationCanceledException)
        {
        }
    }
}`

const TEMPLATES = [
  { key: 'hello', source: TEMPLATE_HELLO },
  { key: 'provider', source: TEMPLATE_PROVIDER },
  { key: 'listener', source: TEMPLATE_LISTENER },
  { key: 'pending', source: TEMPLATE_PENDING },
  { key: 'waterfall', source: TEMPLATE_WATERFALL },
  { key: 'timer', source: TEMPLATE_TIMER },
] as const

/* 编译失败诊断：ScriptCompiler 报告为 `  <message> (at <line>)`（1 起行号）。 */
const LINE_MARK = /\(at (\d+)\)/
interface ParsedDiagnostic { line: number; message: string }

function parseDiagnostics(message: string): ParsedDiagnostic[] {
  const found: ParsedDiagnostic[] = []
  for (const raw of message.split('\n')) {
    const match = LINE_MARK.exec(raw)
    if (match) found.push({ line: Number(match[1]), message: raw.replace(LINE_MARK, '').trim() })
  }
  return found
}

function toEditorDiagnostics(view: EditorView, list: ParsedDiagnostic[]): Diagnostic[] {
  const doc = view.state.doc
  return list
    .filter(item => item.line >= 1 && item.line <= doc.lines)
    .map(item => {
      const line = doc.line(item.line)
      return { from: line.from, to: line.to, severity: 'error' as const, message: item.message }
    })
}

/** 纸墨主题的编辑器面：只给背景/字号/行高与光标色，语法高亮交给 basicSetup 默认。 */
const editorTheme = EditorView.theme({
  '&': { backgroundColor: 'var(--cc-inset)', color: 'var(--cc-ink)', fontSize: '12.5px', borderRadius: '10px' },
  '.cm-content': { fontFamily: 'var(--cc-mono)', lineHeight: '1.7', padding: '10px 0' },
  '.cm-gutters': { backgroundColor: 'var(--cc-inset)', color: 'var(--cc-faint)', border: 'none', paddingLeft: '6px' },
  '.cm-activeLine': { backgroundColor: 'rgba(128, 120, 100, 0.10)' },
  '.cm-activeLineGutter': { backgroundColor: 'transparent', color: 'var(--cc-ink)' },
  '&.cm-focused': { outline: 'none', boxShadow: '0 0 0 3px rgba(128, 120, 100, 0.18)' },
  '.cm-cursor': { borderLeftColor: 'var(--cc-ink)' },
  '.cm-selectionBackground, &.cm-focused .cm-selectionBackground': { backgroundColor: 'rgba(179, 35, 42, 0.18)' },
  '.cm-lintRange-error': { textDecoration: 'underline wavy var(--cc-accent) 1px' },
})

export function PackagesPanel({ store, t }: ConsolePanelProps & { t: (key: string) => string }) {
  const state = useConsoleState(store)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  const [pluginId, setPluginId] = useState('console-probe')
  const [template, setTemplate] = useState('hello')
  const [diagnostics, setDiagnosticsList] = useState<ParsedDiagnostic[]>([])
  const [viewing, setViewing] = useState<{ pluginId: string; version: number; source: string } | undefined>()
  const [assemblies, setAssemblies] = useState<string[] | undefined>()
  const hostRef = useRef<HTMLDivElement>(null)
  const viewRef = useRef<EditorView | undefined>(undefined)

  /* 编辑器只建一次；模板切换/版本载入经 dispatch 换 doc。 */
  useEffect(() => {
    const host = hostRef.current
    if (!host) return
    const view = new EditorView({
      doc: TEMPLATE_HELLO,
      extensions: [basicSetup, StreamLanguage.define(csharp), lintGutter(), editorTheme, EditorView.lineWrapping],
      parent: host,
    })
    viewRef.current = view
    return () => { view.destroy(); viewRef.current = undefined }
  }, [])

  const setSource = (source: string) => {
    viewRef.current?.dispatch({ changes: { from: 0, to: viewRef.current.state.doc.length, insert: source } })
  }

  const clearDiagnostics = () => {
    setDiagnosticsList([])
    const view = viewRef.current
    if (view) view.dispatch(setDiagnostics(view.state, []))
  }

  const applyDiagnostics = (message: string) => {
    const parsed = parseDiagnostics(message)
    setDiagnosticsList(parsed)
    const view = viewRef.current
    if (view) view.dispatch(setDiagnostics(view.state, toEditorDiagnostics(view, parsed)))
  }

  const jumpTo = (line: number) => {
    const view = viewRef.current
    if (!view || line < 1 || line > view.state.doc.lines) return
    const position = view.state.doc.line(line).from
    view.dispatch({ selection: { anchor: position }, scrollIntoView: true })
    view.focus()
  }

  const act = async (work: () => Promise<void>) => {
    setBusy(true); setError(''); setNotice('')
    try { await work(); setNotice(t('settled')) } catch (reason) { setError(String(reason)) } finally {
      try { await store.refresh() } catch (reason) { setError(previous => [previous, String(reason)].filter(Boolean).join(' · ')) }
      setBusy(false)
    }
  }
  const packageAction = (operation: string, id: string, extra?: object) =>
    act(async () => { await store.call(`packages/${operation}`, { pluginId: id, ...extra }) })

  const define = () => act(async () => {
    clearDiagnostics()
    const source = viewRef.current?.state.doc.toString() ?? ''
    try {
      await store.call('packages/define', { pluginId, source })
    } catch (reason) {
      // 编译诊断经 Error.message 回来（400 error 字段）；有行号就对齐到编辑器。
      applyDiagnostics(reason instanceof Error ? reason.message : String(reason))
      throw reason
    }
  })

  const loadVersion = async (pkg: ConsolePackage, version: number) => {
    setBusy(true); setError('')
    try {
      const record = await store.call<ConsolePackageVersion>('packages/source', { pluginId: pkg.pluginId, version })
      setViewing({ pluginId: pkg.pluginId, version, source: record.serverSource })
    } catch (reason) { setError(String(reason)) } finally { setBusy(false) }
  }

  const editVersion = async (pkg: ConsolePackage, version: number) => {
    setBusy(true); setError('')
    try {
      const record = await store.call<ConsolePackageVersion>('packages/source', { pluginId: pkg.pluginId, version })
      setPluginId(pkg.pluginId)
      setSource(record.serverSource)
      setViewing(undefined)
      clearDiagnostics()
    } catch (reason) { setError(String(reason)) } finally { setBusy(false) }
  }

  const showAssemblies = () => act(async () => {
    // 服务端只有 state 是 GET；无参也要 POST 一个空对象。
    setAssemblies(await store.call<string[]>('script/assemblies', {}))
  })

  return <div className="columns">
    <section><h2>{t('packages')}</h2>
      {error && <p role="alert" className="error">{t('error')}: {error}</p>}{notice && <p role="status">{notice}</p>}
      {!state ? <p>{t('loading')}</p> : <>
        {state.packages.length === 0 && <p>{t('empty')}</p>}
        {state.packages.map(pkg => <article key={pkg.pluginId} className="cc-pkg" data-testid={`pkg-${pkg.pluginId}`}>
          <div className="cc-pkg-head"><i className={`cc-dot${pkg.phase === 'active' ? ' ok' : pkg.phase === 'failed' || pkg.phase === 'faulted' ? ' bad' : ' warn'}`} aria-hidden="true" /><h3>{pkg.pluginId}</h3>
            <span className={`cc-badge${pkg.phase === 'active' ? ' ok' : pkg.phase === 'failed' || pkg.phase === 'faulted' ? ' bad' : ''}`}>{pkg.phase}</span></div>
          <div className="cc-kv"><span>{t('state')}: <b>{pkg.phase}</b></span><span>{t('version')}: <b>{pkg.current?.version ?? '—'} / {pkg.next?.version ?? '—'}</b></span><span>gen: <b>{pkg.generation}</b></span></div>
          {pkg.phase === 'faulted' && <p role="alert" className="error">{t('faultedCopy')}</p>}
          {pkg.lastFailure && <p className="error">{pkg.lastFailure.message}</p>}
          {pkg.versions.length > 0 && <div className="cc-kv"><span>{t('history')}:</span>
            <ul className="cc-chips">{pkg.versions.map(version => <li key={version}>
              v{version}{pkg.current?.version === version ? ` · ${t('current')}` : ''}
              <Button variant="ghost" disabled={busy} onClick={() => { void loadVersion(pkg, version) }}>{t('view')}</Button>
              <Button variant="ghost" disabled={busy} onClick={() => { void editVersion(pkg, version) }}>{t('editVersion')}</Button>
              <Button variant="ghost" disabled={busy || pkg.phase === 'faulted'}
                onClick={() => { void packageAction('run-version', pkg.pluginId, { version }) }}>{t('runVersion')}</Button>
            </li>)}</ul></div>}
          {viewing?.pluginId === pkg.pluginId && <details open><summary>v{viewing.version}</summary><pre>{viewing.source}</pre></details>}
          <div className="toolbar">{(['run', 'stop', 'rollback'] as const).map(operation => <Button key={operation} disabled={busy || pkg.phase === 'faulted'} variant="outline" onClick={() => { void packageAction(operation, pkg.pluginId) }}>{t(operation)}</Button>)}<Button disabled={busy} onClick={() => { if (confirm(`${t('remove')}: ${pkg.pluginId}?`)) void packageAction('undefine', pkg.pluginId) }}>{t('remove')}</Button></div>
        </article>)}

        {state.retired.length > 0 && <section data-testid="retired-artifacts"><h2>{t('retired')}</h2>
          <ul className="rows">{state.retired.map((artifact, index) => <li key={`${artifact.owner}:${artifact.source}:${artifact.generation}:${index}`}>
            <div className="cc-kv">
              <span><b>{artifact.owner}</b></span>
              <span className="path">{artifact.packageId ?? artifact.source}</span>
              <span>gen <b>{artifact.generation}</b></span>
              <span className={`cc-badge${artifact.retained ? artifact.overGrace ? ' bad' : ' warn' : ' ok'}`}>
                {artifact.retained ? artifact.overGrace ? t('overGrace') : t('retained') : t('reclaimed')}</span>
              {artifact.retentionLimitExceeded && <span className="cc-badge warn">{t('overLimit')}</span>}
            </div>
            <small>{artifact.retiredAt}</small>
          </li>)}</ul>
        </section>}
      </>}
    </section>

    <section>
      <h2>{t('lab')}</h2>
      <label>{t('plugin')}<Input aria-label="Plugin ID" value={pluginId} onChange={event => setPluginId(event.target.value)} /></label>
      <label>{t('template')}<select aria-label="Template" value={template}
        onChange={event => {
          setTemplate(event.target.value)
          const next = TEMPLATES.find(item => item.key === event.target.value)
          if (next) { setSource(next.source); clearDiagnostics() }
        }}>
        {TEMPLATES.map(item => <option key={item.key} value={item.key}>{t(`tpl.${item.key}`)}</option>)}
      </select></label>
      <div ref={hostRef} className="cc-editor" data-testid="source-editor" />
      {diagnostics.length > 0 && <ul className="cc-mini" data-testid="source-diagnostics">
        {diagnostics.map((item, index) => <li key={index}>
          <Button variant="ghost" onClick={() => jumpTo(item.line)}>L{item.line}</Button> {item.message}
        </li>)}
      </ul>}
      <div className="toolbar">
        <Button variant="primary" className="cc-btn-primary" disabled={busy} onClick={() => { void define() }}>{t('define')}</Button>
        <Button variant="outline" disabled={busy} onClick={() => { void showAssemblies() }}>{t('assemblies')}</Button>
      </div>
      {assemblies && <details open><summary>{t('assemblies')} ({assemblies.length})</summary>
        <pre>{assemblies.join('\n')}</pre></details>}
    </section>
  </div>
}
