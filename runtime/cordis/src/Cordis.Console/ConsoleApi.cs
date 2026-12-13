using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Cordis.Hmr;
using Cordis.Loader;
using Cordis.PluginLoading;
using Cordis.Scripting;
using Cordis.Supervision;

namespace Cordis.Console;

/// <summary>已有组合 authority 的控制台适配缝；不创建或挂载第二份组合。</summary>
public interface IConsoleManagement
{
    /// <summary>读取实际组合、fiber 与服务的当前状态。</summary>
    ValueTask<ConsolePanelState> GetStateAsync(CancellationToken cancellation = default);
    /// <summary>验证并预览 patch，不改变组合。</summary>
    ValueTask<ConsolePatchPreview> PreviewAsync(string yaml, CancellationToken cancellation = default);
    /// <summary>
    /// 经既有组合事务应用 patch；<paramref name="baseRevision"/> 是预览返回的 CAS
    /// token，非正值被结构化拒绝且不发生任何变更。
    /// </summary>
    ValueTask<ConsoleApplyResult> ApplyAsync(string yaml, long baseRevision, CancellationToken cancellation = default);

    /// <summary>
    /// 重启一个 composition-owned row 的 fiber（#195）。非组合 fiber、过期 revision、
    /// 过期 generation 与被保护的 self-row 都在副作用之前结构化拒绝。
    /// </summary>
    ValueTask<ConsoleFiberRestartResult> RestartFiberAsync(
        string fiberId,
        long generation,
        long expectedRevision,
        string? forbiddenRowId = null,
        CancellationToken cancellation = default);

    /// <summary>
    /// 预览环境变量替换（<c>${VAR}</c>/<c>${VAR:-fallback}</c>）在任意 YAML 文本上的
    /// 效果（#195）：逐变量解析表加完整渲染结果，不触碰挂载状态。
    /// </summary>
    ValueTask<ConsoleEnvPreview> PreviewEnvironmentAsync(string yaml, CancellationToken cancellation = default);
}

/// <summary>一次 per-fiber restart 的结构化终态。</summary>
/// <param name="Outcome">restarted / conflict / unknown-fiber / not-composition-owned / stale-generation / protected-row。</param>
public sealed record ConsoleFiberRestartResult(string Outcome);

/// <summary>一条控制台通知；<see cref="Seq"/> 大于 0 时是 ledger 事实（可续读游标）。</summary>
public sealed record ConsoleEvent(string Event, JsonNode? Data, long Seq = 0);

/// <summary>两个宿主共用的纯方法到 JSON 控制面；HTTP 与认证由各宿主适配。</summary>
public sealed class ConsoleApi(
    IConsoleManagement management,
    DynamicPackageRegistry packages,
    IConsoleLog log,
    Context context,
    string selfRowId,
    string ownerKey,
    ConsoleLedger? ledger = null,
    PluginHandle? incidentActivation = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>手动派发串行化门禁：并发 dispatch 请求排队，trace 窗口不串台。</summary>
    private readonly SemaphoreSlim _dispatchGate = new(1, 1);

    /// <summary>本 API 安装过的 tracer；foreign tracer 在任何时候都不被覆盖或卸载。</summary>
    private ConsoleEventTracer? _tracer;
    private readonly object _tracerGate = new();

    /// <summary>所有已实现操作。未声明操作必须返回不存在，不能假装成功。</summary>
    public static IReadOnlySet<string> Operations { get; } = new HashSet<string>(StringComparer.Ordinal)
    { "state", "patch/preview", "patch/apply", "patch/env", "fibers/restart",
      "packages/define", "packages/run", "packages/run-version", "packages/stop", "packages/rollback",
      "packages/undefine", "packages/source", "script/assemblies",
      "events/listeners", "events/trace", "events/traces", "events/dispatch",
      "scopes", "scenarios/list", "scenarios/run" };

    /// <summary>调既有 authority，并投影真实返回值。</summary>
    public async ValueTask<JsonNode?> InvokeAsync(string operation, JsonObject body, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        switch (operation)
        {
            case "state":
                var state = JsonSerializer.SerializeToNode(await management.GetStateAsync(cancellation).ConfigureAwait(false), Json)!.AsObject();
                state["selfRowId"] = selfRowId;
                var metadata = packages.Metadata()
                    .ToDictionary(entry => entry.PluginId, StringComparer.Ordinal);
                state["packages"] = JsonSerializer.SerializeToNode(packages.List().Select(package => new
                {
                    package.PluginId,
                    package.Running,
                    Phase = package.Phase.ToString().ToLowerInvariant(),
                    package.Generation,
                    package.LastFailure,
                    package.RunId,
                    Versions = metadata.TryGetValue(package.PluginId, out var entry)
                        ? entry.Versions
                        : [],
                    Current = Version(package.Current),
                    Next = Version(package.Next),
                }), Json);
                // watcher 在组合挂载之后才 provide（Program.cs --watch），必须每次惰性解析。
                var watcher = context.Get<HotReloadWatcher>();
                var hmr = watcher?.Snapshot();
                state["hmr"] = hmr is null ? null : JsonSerializer.SerializeToNode(new
                {
                    hmr.Running,
                    hmr.Faulted,
                    hmr.Fault,
                    hmr.Converged,
                    hmr.PendingFiles,
                    hmr.PendingCleanups,
                    RetentionGraceMilliseconds = hmr.RetentionGracePeriod.TotalMilliseconds,
                    Files = hmr.Files.Select(file => new
                    {
                        file.File,
                        file.Generation,
                        file.Active,
                    }).ToArray(),
                }, Json);
                state["retired"] = JsonSerializer.SerializeToNode(
                    RetiredProjections(packages.RetiredAssemblies, "packages", TimeSpan.FromMinutes(1))
                        .Concat(RetiredProjections(
                            watcher?.RetiredAssemblies ?? [],
                            "hmr",
                            hmr?.RetentionGracePeriod ?? TimeSpan.FromMinutes(1))),
                    Json);
                state["logs"] = JsonSerializer.SerializeToNode(log.Snapshot(), Json);
                state["supervisor"] = JsonSerializer.SerializeToNode(ProjectSupervisor(ReadSupervisorSnapshot(context)), Json);
                // #1030：版本化可选边界投影。注册表/证据来源缺席都显式为不可用，
                // 不显示成功或空集成功；每条投影保留自己的 observedAt/source。
                state["boundary"] = ProjectBoundary(context);
                state["invocationEvidence"] = await ProjectInvocationEvidenceAsync(context, cancellation).ConfigureAwait(false);
                return state;
            case "patch/preview":
                return JsonSerializer.SerializeToNode(await management.PreviewAsync(Text(body, "yaml"), cancellation).ConfigureAwait(false), Json);
            case "patch/apply":
                // wire 上的 CAS token：缺失/非法/非正一律按 0 处理，由 authority 结构化
                // 拒绝（outcome=rejected），不在门禁层抛异常或静默放行。
                var baseRevision = body["baseRevision"] is JsonValue revisionValue
                    && revisionValue.TryGetValue<long>(out var revision)
                    ? revision
                    : 0L;
                return JsonSerializer.SerializeToNode(
                    await management.ApplyAsync(Text(body, "yaml"), baseRevision, cancellation).ConfigureAwait(false),
                    Json);
            case "patch/env":
                return JsonSerializer.SerializeToNode(
                    await management.PreviewEnvironmentAsync(Text(body, "yaml"), cancellation).ConfigureAwait(false),
                    Json);
            case "script/assemblies":
                return JsonSerializer.SerializeToNode(ScriptCompiler.ScriptVisibleAssemblyPaths(), Json);
            case "fibers/restart":
                return JsonSerializer.SerializeToNode(await management.RestartFiberAsync(
                    Text(body, "fiberId"),
                    Long(body, "generation"),
                    Long(body, "baseRevision"),
                    forbiddenRowId: selfRowId,
                    cancellation: cancellation).ConfigureAwait(false), Json);
            case "packages/define":
                return new JsonObject
                {
                    ["version"] = packages.Define(
                    Text(body, "pluginId"), Text(body, "source"), ownerKey,
                    clientSource: OptionalText(body, "clientSource"))
                };
            case "packages/run":
                return new JsonObject { ["runId"] = await packages.RunAsync(Text(body, "pluginId"), cancellation).ConfigureAwait(false) };
            case "packages/run-version":
                return new JsonObject
                {
                    ["runId"] = await packages.RunVersionAsync(
                        Text(body, "pluginId"),
                        VersionNumber(body),
                        cancellation).ConfigureAwait(false),
                };
            case "packages/source":
                var pluginId = Text(body, "pluginId");
                var versionNumber = VersionNumber(body);
                var version = packages.GetVersion(pluginId, versionNumber)
                    ?? throw new ArgumentException(
                        $"dynamic plugin '{pluginId}' has no version {versionNumber}");
                return JsonSerializer.SerializeToNode(version, Json);
            case "packages/stop":
                await packages.StopAsync(Text(body, "pluginId"), cancellation).ConfigureAwait(false);
                return new JsonObject { ["stopped"] = true };
            case "packages/rollback":
                return new JsonObject { ["version"] = await packages.RollbackAsync(Text(body, "pluginId"), cancellation).ConfigureAwait(false) };
            case "packages/undefine":
                return new JsonObject { ["removed"] = await packages.UndefineAsync(Text(body, "pluginId"), ownerKey, cancellation).ConfigureAwait(false) };
            case "events/listeners":
                return new JsonObject
                {
                    ["listeners"] = JsonSerializer.SerializeToNode(
                        context.Events.SnapshotListeners().Select(listener => new
                        {
                            listener.Event,
                            listener.OwnerFiberId,
                            listener.Scoped,
                            listener.Filtered,
                        }), Json),
                    // 手动派发控制台的事件契约白名单；不在表内的事件被 dispatch 拒绝。
                    ["contracts"] = JsonSerializer.SerializeToNode(ConsoleDemoEvents.Contracts, Json),
                };
            case "events/trace":
                return TraceControl(Bool(body, "enabled"));
            case "events/traces":
                var recorder = _tracer;
                if (body["clear"] is JsonValue clearValue
                    && clearValue.TryGetValue<bool>(out var clear)
                    && clear)
                {
                    recorder?.Clear();
                }
                var installed = context.Events.Tracer;
                var own = installed is not null && ReferenceEquals(installed, recorder);
                return new JsonObject
                {
                    ["tracing"] = own,
                    ["foreign"] = installed is not null && !own,
                    ["count"] = recorder?.Count ?? 0,
                    ["total"] = recorder?.TotalRecorded ?? 0,
                    ["traces"] = JsonSerializer.SerializeToNode(recorder?.Snapshot() ?? [], Json),
                };
            case "events/dispatch":
                return await DispatchDemoEventAsync(body, cancellation).ConfigureAwait(false);
            case "scopes":
                // Root 在 bounded context 上抛 RejectRootAccess：回退到自身 scope，
                // 用 rooted=false 告诉面板这不是整棵树。
                Context observed;
                var rooted = true;
                try
                {
                    observed = context.Root;
                }
                catch (Exception)
                {
                    observed = context;
                    rooted = false;
                }
                return new JsonObject
                {
                    ["rooted"] = rooted,
                    ["scope"] = ProjectScope(observed.Scope.SnapshotDiagnostics()),
                };
            case "scenarios/list":
                return new JsonObject
                {
                    ["scenarios"] = JsonSerializer.SerializeToNode(ScenarioRunner.Scenarios, Json),
                };
            case "scenarios/run":
                return JsonSerializer.SerializeToNode(
                    await ScenarioRunner.RunAsync(Text(body, "id"), cancellation).ConfigureAwait(false),
                    Json);
            default: throw new ArgumentException("Unknown console operation.", nameof(operation));
        }
    }

    /// <summary>请求拥有的通知订阅；断开或 owner 卸载时释放全部监听器。</summary>
    public IAsyncEnumerable<ConsoleEvent> EventsAsync(CancellationToken cancellation = default)
        => EventsAsync(fromSeq: 0, epoch: null, cancellation);

    /// <summary>
    /// snapshot-then-stream（#194）：先回放 ledger 里 <paramref name="fromSeq"/> 之后的事实，
    /// 再无缝续读实时事实。epoch 不匹配或游标已被环形淘汰时不伪造历史，发一条
    /// <c>resync</c>（携带新 epoch 与当前区间）让客户端重拉 state 后从当前末尾续读。
    /// </summary>
    /// <param name="fromSeq">客户端已看到的最后一条 seq；0 表示从头回放。</param>
    /// <param name="epoch">客户端上次连接的进程代；null 表示首连。</param>
    /// <param name="cancellation">请求取消。</param>
    public async IAsyncEnumerable<ConsoleEvent> EventsAsync(
        long fromSeq,
        string? epoch,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        if (ledger is null)
        {
            await foreach (var item in LegacyEventsAsync(cancellation).ConfigureAwait(false)) yield return item;
            yield break;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation, context.Scope.Cancellation);
        // incidents 聚合的订阅要等挂载激活 settle 后才可见：否则首个 GET 与激活之间
        // 存在丢 supervisor 事实的窗口（未挂 supervisor 的组合里它立即返回）。
        if (incidentActivation is not null) await incidentActivation.AwaitSettledAsync().ConfigureAwait(false);
        // subscribe-before-snapshot：登记 waiter 之后、快照之前到达的事实两处都有，
        // 由 seq > lastSent 去重，订阅窗口零丢失。
        var (waiter, snapshot, subscription) = ledger.Subscribe(fromSeq);
        try
        {
            var lastSent = fromSeq;
            if (!snapshot.CanResumeFrom(fromSeq) || epoch is not null && epoch != snapshot.Epoch)
            {
                yield return new("resync", JsonSerializer.SerializeToNode(new
                {
                    snapshot.Epoch,
                    snapshot.FirstSeq,
                    snapshot.LastSeq,
                }, Json), 0);
                lastSent = snapshot.LastSeq;
            }
            else
            {
                yield return new("ready", JsonSerializer.SerializeToNode(new
                {
                    snapshot.Epoch,
                    snapshot.LastSeq,
                }, Json), 0);
                foreach (var entry in snapshot.Entries)
                {
                    if (entry.Seq <= lastSent) continue;
                    lastSent = entry.Seq;
                    // 日志历史由 state 的有界缓冲供（面板冷启动读 state.logs）；事件流
                    // 只回放事实，避免同一份日志两处投影、也避免 log 自带的行号 seq
                    // 与事实的 ledger seq 在客户端混淆。
                    if (string.Equals(entry.Event, "log", StringComparison.Ordinal)) continue;
                    yield return new(entry.Event, entry.Data?.DeepClone(), entry.Seq);
                }
            }

            // 慢消费者被 ledger 终止（waiter 完成）时不能在 catch 里 yield：
            // 由循环条件退出后统一发 resync。
            var overflowed = false;
            while (!lifetime.IsCancellationRequested && !overflowed)
            {
                ConsoleLedgerEntry? read = null;
                try
                {
                    read = await waiter.ReadAsync(lifetime.Token).ConfigureAwait(false);
                }
                catch (ChannelClosedException)
                {
                    overflowed = true;
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    break;
                }
                if (read is null) continue;
                if (read.Seq <= lastSent) continue;
                lastSent = read.Seq;
                yield return new(read.Event, read.Data?.DeepClone(), read.Seq);
            }
            if (overflowed)
                yield return new("resync", JsonSerializer.SerializeToNode(new
                {
                    ledger.Epoch,
                    Reason = waiter.Completion.Exception?.InnerException?.Message ?? "consumer fell behind",
                }, Json));
        }
        finally { subscription.Dispose(); }
    }

    private async IAsyncEnumerable<ConsoleEvent> LegacyEventsAsync([EnumeratorCancellation] CancellationToken cancellation = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation, context.Scope.Cancellation);
        var channel = Channel.CreateBounded<ConsoleEvent>(256);
        void Publish(string name, object value)
        {
            if (!channel.Writer.TryWrite(new(name, JsonSerializer.SerializeToNode(value, Json))))
                channel.Writer.TryComplete(new InvalidOperationException("Console event consumer fell behind; reload state."));
        }
        using var fiber = context.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact => Publish("fiber", new
        { fact.FiberId, fact.Generation, Phase = fact.Phase.ToString().ToLowerInvariant(), Failure = fact.Failure?.Message }));
        using var update = context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => Publish("update", new
        { fact.UpdateId, Phase = fact.Phase.ToString().ToLowerInvariant(), Failure = fact.Failure?.Message }));
        // 请求拥有独立 inject fiber：supervisor 服务替换/移除会先回收旧订阅，SSE 不重挂。
        // 每次激活先订阅再读历史，用 exact service generation 挡住迟到回调与队列里的旧事件。
        await using var requestScope = context.Fork();
        var follow = requestScope.Inject([typeof(ILifecycleSupervisor)], owner =>
        {
            var generation = SupervisorGeneration(owner);
            var supervisor = owner.Get<ILifecycleSupervisor>();
            if (supervisor is null || generation is null || generation != SupervisorGeneration(owner)) return;
            var gate = new object();
            var active = true;
            var published = new Dictionary<long, LifecycleIncident>();
            owner.OnDispose(() => { lock (gate) active = false; });
            void PublishIncident(LifecycleIncident incident)
            {
                lock (gate)
                {
                    if (!active || owner.Scope.Cancellation.IsCancellationRequested
                        || generation != SupervisorGeneration(owner)) return;
                    // callback 只是唤醒信号：排队的旧版本不能覆盖 replay 或较新的 live 值。
                    // 在发布锁内读取权威当前值，按完整内容去重，保留同 severity 的 action 更新。
                    var history = supervisor.Snapshot().Incidents;
                    var retained = history.Select(item => item.Seq).ToHashSet();
                    foreach (var seq in published.Keys.Where(seq => !retained.Contains(seq)).ToArray())
                        published.Remove(seq);
                    var current = history.FirstOrDefault(item => item.Seq == incident.Seq);
                    // 有界历史已淘汰的通知不再有可验证的当前版本，不回放其过期 payload。
                    if (current is null || (published.TryGetValue(current.Seq, out var previous)
                        && current == previous)) return;
                    published[current.Seq] = current;
                    Publish("incident", ProjectIncident(current));
                }
            }
            lock (gate)
            {
                supervisor.Subscribe(owner, incident =>
                {
                    PublishIncident(incident);
                    return ValueTask.CompletedTask;
                });
                foreach (var incident in supervisor.Snapshot().Incidents)
                {
                    PublishIncident(incident);
                }
            }
        });
        await follow.AwaitSettledAsync().ConfigureAwait(false);
        await follow.Completion.ConfigureAwait(false);
        Action<ConsoleLogLine> onLog = line => Publish("log", line);
        log.Appended += onLog;
        try
        {
            yield return new("ready", null);
            await foreach (var item in channel.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false)) yield return item;
        }
        finally { log.Appended -= onLog; }
    }

    private static object? Version(DynamicPackageVersion? value) => value is null ? null : new { value.Version, value.ServerSource, value.ClientSource };

    /// <summary>
    /// 投影退休 artifact 为 detached wire 形状：owner 区分 packages 与 hmr 两个 tracker，
    /// overGrace 在服务端按各自 grace 计算，客户端不做时间语义推断。
    /// </summary>
    private static IEnumerable<object> RetiredProjections(
        IReadOnlyList<RetiredArtifact> artifacts,
        string owner,
        TimeSpan grace)
    {
        var threshold = DateTimeOffset.UtcNow - grace;
        return artifacts.Select(artifact => (object)new
        {
            Owner = owner,
            artifact.Source,
            artifact.PackageId,
            artifact.Generation,
            artifact.RetiredAt,
            Retained = artifact.IsRetained,
            OverGrace = artifact.IsRetained
                && (artifact.RetentionLimitExceeded || artifact.RetiredAt < threshold),
            artifact.RetentionLimitExceeded,
        });
    }

    private static LifecycleHealthSnapshot? ReadSupervisorSnapshot(Context current)
    {
        while (true)
        {
            var generation = SupervisorGeneration(current);
            var snapshot = current.Get<ILifecycleSupervisor>()?.Snapshot();
            if (generation == SupervisorGeneration(current)) return snapshot;
        }
    }

    private static long? SupervisorGeneration(Context current)
        => current.Registry.SnapshotServices().FirstOrDefault(service =>
            service.Key == typeof(ILifecycleSupervisor) && service.Published)?.ServiceGeneration;

    private static object? ProjectSupervisor(LifecycleHealthSnapshot? snapshot)
        => snapshot is null
            ? null
            : new
            {
                Health = snapshot.Health.ToString().ToLowerInvariant(),
                Incidents = snapshot.Incidents.Select(ProjectIncident).ToArray(),
            };

    /// <summary>
    /// #1030 边界状态投影：注册表缺席显式为不可用（不是「没有边界」）；同一次
    /// state 读取只取一次快照，条目各自带 observedAt/source，不把多个适配器的
    /// 独立观察拼成「原子快照」。只投影声明字段，不输出凭据或原始 payload。
    /// </summary>
    private static JsonObject ProjectBoundary(Context current)
    {
        var collectedAt = DateTimeOffset.UtcNow;
        JsonObject Unavailable(string reason, string? detail = null)
        {
            var payload = new JsonObject
            {
                ["version"] = ConsoleBoundaryProjection.Version,
                ["available"] = false,
                ["reason"] = reason,
                ["collectedAt"] = collectedAt,
                ["entries"] = new JsonArray(),
            };
            if (detail is not null) payload["detail"] = detail;
            return payload;
        }

        var registry = current.Get<IBoundaryStateRegistry>();
        if (registry is null) return Unavailable(ConsoleBoundaryProjection.RegistryAbsentReason);

        IReadOnlyList<BoundaryStateView> views;
        try
        {
            views = registry.Snapshot();
        }
        catch (Exception error)
        {
            // 投影工厂契约是无抛出；诊断面兜底只把源故障标成不可用，不吞成空集成功。
            return Unavailable("boundary-registry-failed", error.GetType().Name);
        }

        return new JsonObject
        {
            ["version"] = ConsoleBoundaryProjection.Version,
            ["available"] = true,
            ["collectedAt"] = collectedAt,
            ["entries"] = JsonSerializer.SerializeToNode(views.Select(view => new
            {
                view.Identity.AdapterKind,
                view.Identity.InstanceId,
                view.Identity.MountId,
                view.Identity.ActivationGeneration,
                view.Identity.ConnectionEpoch,
                view.Identity.ContractVersion,
                State = BoundaryStateName(view.State),
                view.ObservedAt,
                view.Source,
                view.LastErrorCode,
            }), Json),
        };
    }

    /// <summary>
    /// #1030 调用证据投影：来源缺席 = 不可观察（不是「无调用」也不是「历史未保留」）；
    /// 权威自述确实不保留历史时才带 historyRetained=false。未知执行确定性保持未知本身。
    /// 两轴与 retry disposition 原样透传，控制台不自行推断成功或生成自动重试动作。
    /// 历史事实的读取沿既有 session/receipt 权威；本面不建第二份历史账本。
    /// </summary>
    private static async ValueTask<JsonObject> ProjectInvocationEvidenceAsync(
        Context current,
        CancellationToken cancellation)
    {
        var collectedAt = DateTimeOffset.UtcNow;
        JsonObject Unavailable(string reason, string? detail = null)
        {
            var payload = new JsonObject
            {
                ["version"] = ConsoleBoundaryProjection.Version,
                ["available"] = false,
                ["reason"] = reason,
                ["collectedAt"] = collectedAt,
                ["entries"] = new JsonArray(),
            };
            if (detail is not null) payload["detail"] = detail;
            return payload;
        }

        var source = current.Get<IConsoleInvocationEvidenceSource>();
        if (source is null) return Unavailable(ConsoleBoundaryProjection.EvidenceSourceAbsentReason);
        if (source.ProjectionVersion != ConsoleBoundaryProjection.Version)
        {
            return Unavailable(ConsoleBoundaryProjection.UnsupportedEvidenceVersionReason);
        }

        ConsoleInvocationEvidenceSnapshot snapshot;
        try
        {
            snapshot = await source.SnapshotAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return Unavailable("evidence-source-failed", error.GetType().Name);
        }

        if (!snapshot.Available)
        {
            return Unavailable(snapshot.UnavailableReason ?? "evidence-source-unavailable");
        }

        return new JsonObject
        {
            ["version"] = ConsoleBoundaryProjection.Version,
            ["available"] = true,
            ["authority"] = snapshot.Authority,
            ["historyRetained"] = snapshot.HistoryRetained,
            ["collectedAt"] = collectedAt,
            ["entries"] = JsonSerializer.SerializeToNode(snapshot.Entries.Select(entry => new
            {
                entry.OperationId,
                entry.Attempt,
                entry.RowKey,
                Boundary = entry.Boundary is null ? null : new
                {
                    entry.Boundary.AdapterKind,
                    entry.Boundary.InstanceId,
                    entry.Boundary.MountId,
                    entry.Boundary.ActivationGeneration,
                    entry.Boundary.ConnectionEpoch,
                    entry.Boundary.ContractVersion,
                },
                entry.DispatchStage,
                entry.ObservationSource,
                entry.ExecutionCertainty,
                entry.DeliveryStatus,
                entry.BusinessOutcome,
                entry.RetryDisposition,
                entry.QueryEntry,
                entry.Cause,
                entry.ObservedAt,
            }), Json),
        };
    }

    private static string BoundaryStateName(BoundaryLifecycleState state) => state switch
    {
        BoundaryLifecycleState.Starting => "starting",
        BoundaryLifecycleState.Ready => "ready",
        BoundaryLifecycleState.Retiring => "retiring",
        BoundaryLifecycleState.Unavailable => "unavailable",
        BoundaryLifecycleState.Disposed => "disposed",
        _ => state.ToString().ToLowerInvariant(),
    };

    private static object ProjectIncident(LifecycleIncident incident)
        => new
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
            incident.PackageId,
            incident.PackageGeneration,
            incident.ArtifactId,
            incident.ArtifactGeneration,
            incident.CorrelationId,
            incident.Recoverability,
            incident.RequiredAction,
        };
    /// <summary>
    /// 事件 tracer 开关（#196）：只在 <see cref="Events.Tracer"/> 空位时安装自己的
    /// recorder；已有 foreign tracer 时如实返回 <c>foreign: true</c>，不覆盖、不卸载。
    /// </summary>
    private JsonObject TraceControl(bool enable)
    {
        // 安装/摘除必须原子：两个并发 enable 各自 new 实例会让 _tracer 与
        // Events.Tracer 指向不同对象，disable 的 ReferenceEquals 判空失败，
        // 赢家实例永久挂死——整个读写区收进同一把锁。
        lock (_tracerGate)
        {
            var installed = context.Events.Tracer;
            if (enable)
            {
                if (installed is null)
                {
                    _tracer ??= new ConsoleEventTracer();
                    context.Events.Tracer = _tracer;
                    installed = _tracer;
                }
                var own = ReferenceEquals(installed, _tracer);
                return new JsonObject
                {
                    ["tracing"] = own,
                    ["foreign"] = !own,
                    ["count"] = _tracer?.Count ?? 0,
                    ["total"] = _tracer?.TotalRecorded ?? 0,
                };
            }
            if (installed is not null && ReferenceEquals(installed, _tracer))
            {
                context.Events.Tracer = null;
            }
            return new JsonObject
            {
                ["tracing"] = false,
                ["foreign"] = context.Events.Tracer is not null,
                ["count"] = _tracer?.Count ?? 0,
                ["total"] = _tracer?.TotalRecorded ?? 0,
            };
        }
    }

    /// <summary>
    /// 手动派发一个 demo 事件（#196）。只有 <see cref="ConsoleDemoEvents"/> 声明过参数
    /// 契约的事件允许手动派发——不把任意 JsonElement 伪装成 listener 的真实载荷类型。
    /// waterfall 的 terminal 由服务端固定（<c>"terminal"</c>），listener 的 next 进入
    /// 后续 listener 与该 terminal。派发故障以 200 + <c>fault</c> 返回：传播本身就是演示内容。
    /// </summary>
    private async ValueTask<JsonObject> DispatchDemoEventAsync(JsonObject body, CancellationToken cancellation)
    {
        var name = Text(body, "event");
        var contract = ConsoleDemoEvents.Find(name)
            ?? throw new ArgumentException(
                $"not-demo-event: '{name}' has no declared parameter contract; " +
                $"dispatchable events: {string.Join(", ", ConsoleDemoEvents.Contracts.Select(c => c.Event))}.");
        var args = CoerceArgs(body);
        if (args.Length < contract.MinArgs || args.Length > contract.MaxArgs)
        {
            throw new ArgumentException(
                $"'{name}' declares [{contract.MinArgs}..{contract.MaxArgs}] args ({contract.Summary}); got {args.Length}.");
        }
        var mode = body["mode"] is JsonValue modeValue
            && modeValue.TryGetValue<string>(out var parsed)
            && !string.IsNullOrEmpty(parsed)
                ? parsed
                : "emit";

        await _dispatchGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var recorder = _tracer;
            var tracing = recorder is not null && ReferenceEquals(context.Events.Tracer, recorder);
            var traceStart = tracing ? recorder!.TotalRecorded : 0L;
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            object? result = null;
            string? fault = null;
            string? faultType = null;
            try
            {
                switch (mode)
                {
                    case "emit":
                        await context.Events.EmitAsync(context, name, args).ConfigureAwait(false);
                        break;
                    case "parallel":
                        await context.Events.ParallelAsync(context, name, args).ConfigureAwait(false);
                        break;
                    case "serial":
                        result = await context.Events.SerialAsync(context, name, args).ConfigureAwait(false);
                        break;
                    case "bail":
                        result = await context.Events.BailAsync(context, name, args).ConfigureAwait(false);
                        break;
                    case "waterfall":
                        // terminal 固定由服务端控制；listener 的 next() 才进入它。
                        result = await context.Events.WaterfallAsync<object?>(
                            context, name, () => new ValueTask<object?>("terminal"), args).ConfigureAwait(false);
                        break;
                    case "contained":
                        context.Events.EmitContained(context, name, args);
                        break;
                    default:
                        throw new ArgumentException($"Unknown dispatch mode '{mode}'.");
                }
            }
            catch (Exception failure)
            {
                fault = failure.Message;
                faultType = failure.GetType().Name;
            }
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            // 只截取本次派发窗口内到达的 trace；contained 是 fire-and-forget，
            // listener 可能在响应之后才跑完，窗口内缺席是诚实投影。
            JsonArray? window = null;
            if (tracing)
            {
                var snapshot = recorder!.Snapshot();
                var produced = (int)Math.Clamp(recorder.TotalRecorded - traceStart, 0, snapshot.Length);
                window = new JsonArray(snapshot
                    .Skip(snapshot.Length - produced)
                    .Select(trace => (JsonNode)JsonSerializer.SerializeToNode(trace, Json)!)
                    .ToArray());
            }
            return new JsonObject
            {
                ["event"] = name,
                ["mode"] = mode,
                ["settled"] = mode != "contained",
                ["elapsedMicroseconds"] = (long)elapsed.TotalMicroseconds,
                ["result"] = result is JsonNode node
                    ? node.DeepClone()
                    : JsonSerializer.SerializeToNode(result, Json),
                ["fault"] = fault,
                ["faultType"] = faultType,
                ["traced"] = tracing,
                ["traces"] = window,
            };
        }
        finally
        {
            _dispatchGate.Release();
        }
    }

    /// <summary>
    /// wire args → CLR 载荷：JSON string/long/double/bool/null 映射到对应原始类型，
    /// object/array 保留 JsonNode——绝不自动转 listener 声明的参数类型。
    /// </summary>
    private static object?[] CoerceArgs(JsonObject body)
        => body["args"] is not JsonArray list
            ? []
            : list.Select(static node => node switch
            {
                null => (object?)null,
                JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
                JsonValue value when value.TryGetValue<long>(out var integral) => integral,
                JsonValue value when value.TryGetValue<double>(out var real) => real,
                JsonValue value when value.TryGetValue<string>(out var text) => text,
                JsonValue other => other.DeepClone(),
                JsonNode other => other.DeepClone(),
            }).ToArray();

    /// <summary>递归投影 scope 诊断快照；state 转小写串供面板直接显示。</summary>
    private static JsonObject ProjectScope(EffectScopeSnapshot scope)
        => new()
        {
            ["scopeId"] = scope.ScopeId,
            ["fiberId"] = scope.FiberId,
            ["state"] = scope.State.ToString().ToLowerInvariant(),
            ["cancellationRequested"] = scope.CancellationRequested,
            ["disposers"] = new JsonArray(scope.Disposers
                .Select(label => JsonValue.Create(label))
                .ToArray<JsonNode>()),
            ["cleanupResidue"] = scope.CleanupResidue,
            ["childCleanupResidue"] = scope.ChildCleanupResidue,
            ["children"] = new JsonArray(scope.Children
                .Select(child => (JsonNode)ProjectScope(child))
                .ToArray()),
        };

    private static string Text(JsonObject body, string field) => body[field] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text)
        ? text : throw new ArgumentException($"Missing string '{field}'.");

    private static long Long(JsonObject body, string field) => body[field] is JsonValue value && value.TryGetValue<long>(out var number) && number > 0
        ? number : throw new ArgumentException($"Missing positive integer '{field}'.");

    /// <summary>version 字段归一化为 int：超 int32 域按参数非法 400，不让 OverflowException 逃逸成 500。</summary>
    private static int VersionNumber(JsonObject body)
    {
        var number = Long(body, "version");
        if (number > int.MaxValue)
        {
            throw new ArgumentException($"'version' {number} exceeds the supported range (1..{int.MaxValue}).");
        }

        return (int)number;
    }

    /// <summary>可选字符串字段：缺席返 null，存在但不是非空字符串按参数非法拒绝（不静默忽略）。</summary>
    private static string? OptionalText(JsonObject body, string field) => body[field] is null
        ? null
        : Text(body, field);

    private static bool Bool(JsonObject body, string field) => body[field] is JsonValue value && value.TryGetValue<bool>(out var flag)
        ? flag : throw new ArgumentException($"Missing bool '{field}'.");
}
