using System.Text.Json;
using Cordis.Hmr;
using Cordis.Loader;
using Cordis.Scripting;
using Cordis.Supervision;

namespace Cordis.Console;

/// <summary>
/// 把进程事实聚合进 <see cref="ConsoleLedger"/>（#194）：fiber 状态、组合事务、
/// <c>internal/error</c>、supervisor 事故、控制台日志与动态包发布。挂载一次，
/// <c>/api/cordis/events</c> 的每个连接都从同一份 ledger 回放。
/// </summary>
/// <remarks>
/// Cordis 事件订阅与 Inject fiber 随调用方 scope 回收；两个 plain C# 事件
/// （<see cref="IConsoleLog.Appended"/> 与 <see cref="DynamicPackageRegistry.PublicationChanged"/>）
/// 由这里注册的 effect 摘除，卸载时不留下悬挂委托。
/// </remarks>
public static class ConsoleLedgerMount
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>
    /// 在 <paramref name="context"/> 的 scope 上挂聚合订阅；返回 supervisor 聚合的
    /// 激活句柄。incidents 的订阅要等该句柄 settle 后才对快照可见——事件连接在
    /// 订阅前 await 它，否则首个 GET 与激活之间存在丢事件窗口。
    /// </summary>
    public static PluginHandle Mount(Context context, ConsoleLedger ledger, IConsoleLog log, DynamicPackageRegistry packages)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(packages);

        context.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact => ledger.Append("fiber", JsonSerializer.SerializeToNode(new
        {
            fact.FiberId,
            fact.Generation,
            Phase = fact.Phase.ToString().ToLowerInvariant(),
            Failure = fact.Failure?.Message,
        }, Json)));
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => ledger.Append("update", JsonSerializer.SerializeToNode(new
        {
            fact.UpdateId,
            Phase = fact.Phase.ToString().ToLowerInvariant(),
            Failure = fact.Failure?.Message,
        }, Json)));
        context.On(LifecycleEvents.Error, args =>
        {
            // 有界纯数据：只保留消息与来源标签，不持有 Exception 引用。
            ledger.Append("internal-error", JsonSerializer.SerializeToNode(new
            {
                Message = args.Length > 0 && args[0] is Exception failure ? failure.Message : null,
                Source = args.Length > 1 && args[1] is string source ? source : null,
            }, Json));
            return ValueTask.FromResult<object?>(null);
        });
        // hmr 事实（cordis/hmr-reload）：挂载了 HotReloadWatcher 的宿主才有产出；
        // 没有 watcher 时该事件类型只是 ledger 的合法成员，回放为空。
        context.On<HotReloadFact>(HotReloadEvents.Reload, fact => ledger.Append("hmr", JsonSerializer.SerializeToNode(new
        {
            fact.File,
            Outcome = fact.Outcome switch
            {
                HotReloadOutcome.Mounted => "mounted",
                HotReloadOutcome.Unmounted => "unmounted",
                HotReloadOutcome.ReadFailed => "read-failed",
                HotReloadOutcome.CompileFailed => "compile-failed",
                HotReloadOutcome.ApplyFailed => "apply-failed",
                HotReloadOutcome.RestoredLastGood => "restored-last-good",
                _ => "unknown",
            },
            fact.Generation,
            fact.Failure,
        }, Json)));

        // supervisor 服务替换/移除会先回收旧订阅；每次激活以 exact service generation
        // 围栏，迟到回调与队列里的旧事故都进不了 ledger。
        var incidents = context.Inject([typeof(ILifecycleSupervisor)], owner =>
        {
            var generation = SupervisorGeneration(owner);
            var supervisor = owner.Get<ILifecycleSupervisor>();
            if (supervisor is null || generation is null || generation != SupervisorGeneration(owner)) return;
            var gate = new object();
            var active = true;
            var published = new Dictionary<long, LifecycleIncident>();
            // 同 seq 事故升级时取代历史里的旧版本：回放只见最新，不回归。
            var ledgerSeqByIncident = new Dictionary<long, long>();
            owner.OnDispose(() => { lock (gate) active = false; });
            void PublishIncident(LifecycleIncident incident)
            {
                lock (gate)
                {
                    if (!active || owner.Scope.Cancellation.IsCancellationRequested
                        || generation != SupervisorGeneration(owner)) return;
                    // callback 只是唤醒信号：发布锁内读权威当前值，按完整内容去重，
                    // 有界历史已淘汰的事故不再回放过期 payload。
                    var history = supervisor.Snapshot().Incidents;
                    var retained = history.Select(item => item.Seq).ToHashSet();
                    foreach (var seq in published.Keys.Where(seq => !retained.Contains(seq)).ToArray())
                        published.Remove(seq);
                    var current = history.FirstOrDefault(item => item.Seq == incident.Seq);
                    if (current is null || (published.TryGetValue(current.Seq, out var previous) && current == previous)) return;
                    published[current.Seq] = current;
                    // Append 返回本条分配到的 seq，原子地记下"这个事故现在住在哪"；
                    // 事后读 LastSeq 会把并发事实的 seq 记错，升级时 supersedes 就会
                    // 从历史里移除无关条目。
                    ledgerSeqByIncident[current.Seq] = ledger.Append(
                        "incident",
                        JsonSerializer.SerializeToNode(ProjectIncident(current), Json),
                        ledgerSeqByIncident.TryGetValue(current.Seq, out var superseded) ? superseded : null);
                }
            }
            lock (gate)
            {
                supervisor.Subscribe(owner, incident =>
                {
                    PublishIncident(incident);
                    return ValueTask.CompletedTask;
                });
                foreach (var incident in supervisor.Snapshot().Incidents) PublishIncident(incident);
            }
        });

        void OnLog(ConsoleLogLine line) => ledger.Append("log", JsonSerializer.SerializeToNode(line, Json));
        log.Appended += OnLog;
        ValueTask OnPublication(DynamicPackagePublication publication)
        {
            ledger.Append("package", JsonSerializer.SerializeToNode(new
            {
                publication.PluginId,
                publication.Version,
                publication.Published,
            }, Json));
            return ValueTask.CompletedTask;
        }
        packages.PublicationChanged += OnPublication;
        context.Effect(() =>
        {
            log.Appended -= OnLog;
            packages.PublicationChanged -= OnPublication;
            return ValueTask.CompletedTask;
        });
        return incidents;
    }

    private static long? SupervisorGeneration(Context current)
        => current.Registry.SnapshotServices().FirstOrDefault(service =>
            service.Key == typeof(ILifecycleSupervisor) && service.Published)?.ServiceGeneration;

    private static object ProjectIncident(LifecycleIncident incident) => new
    {
        incident.Seq,
        incident.Timestamp,
        Severity = incident.Severity.ToString().ToLowerInvariant(),
        incident.Source,
        incident.Summary,
        incident.FiberId,
        incident.FiberGeneration,
        incident.ServiceId,
        incident.ServiceGeneration,
        incident.UpdateId,
        incident.CorrelationId,
        incident.Recoverability,
        incident.RequiredAction,
    };
}
