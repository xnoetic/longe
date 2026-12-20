using Cordis;
using Longe.Core;
using Longe.Fs;
using Longe.Http;
using Longe.Subprocess;

namespace Longe.Sandbox.Local;

/// <summary>Provides the session <see cref="ISandboxState"/>.</summary>
public sealed class SandboxStatePlugin(
    SandboxPolicy policy,
    SandboxEnforcement enforcement,
    string workspaceRoot,
    Action<SandboxStateSnapshot>? sink = null,
    bool allowDangerFullAccess = true) : Plugin
{
    /// <summary>当前宿主是否具备完整的原生文件与进程沙箱隔离（macOS Seatbelt 或 Linux Landlock ABI ≥ 3）。</summary>
    public static bool IsHostConfinementAvailable => SessionSandboxState.NativeAvailable;

    /// <inheritdoc />
    protected override void Apply(Context context)
        => context.Provide<ISandboxState>(new SandboxState(
            policy,
            enforcement,
            workspaceRoot,
            sink,
            allowDangerFullAccess,
            () => context.Get<ISandboxPolicyState>()?.AllowDangerFullAccess ?? true));
}

/// <summary>
/// 同一 scope 提供本地文件和原生进程沙箱。两者逐次读取会话权限，
/// 配置中的 sandbox-state 仅提供缺省工作区，不作为 enforcement 证明。
/// </summary>
public sealed class SandboxedSubprocessPlugin : Plugin
{
    /// <inheritdoc />
    public override IReadOnlyList<Type> Inject { get; } =
        [typeof(ISandboxState), typeof(ISandboxPolicyState), typeof(ISessionSandboxScopes), typeof(IHttpEgressClientFactory)];

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var state = new SessionSandboxState(
            context.Require<ISandboxPolicyState>(),
            context.Require<ISandboxState>(),
            context.Require<ISessionSandboxScopes>());
        var runtime = new SandboxedSubprocessRuntime(
            state, context.Require<IHttpEgressClientFactory>().ChildEnvironment);
        var fs = new SandboxedFileSystem(state);
        context.OnDispose(runtime.DisposeAsync);
        context.Provide<IFileSystem>(fs);
        context.Provide<ISubprocessRuntime>(runtime);
        context.Provide<ISandboxEnforcement>(new NativeEnforcement(context, state, fs, runtime));
    }

    private sealed class NativeEnforcement(
        Context context,
        SessionSandboxState state,
        IFileSystem fs,
        ISubprocessRuntime runtime) : ISandboxEnforcement
    {
        public void EnsureEnforced(ISession session, SandboxPolicy policy)
        {
            var confinement = state.ConfinementStatus();
            if (!confinement.Available
                || !ReferenceEquals(context.Get<IFileSystem>(), fs)
                || !ReferenceEquals(context.Get<ISubprocessRuntime>(), runtime))
            {
                throw new SandboxException(
                    SandboxErrorCodes.Unavailable,
                    $"the native file/process world is unavailable or has been replaced ({confinement.Reason})");
            }

            _ = state.Snapshot(session);
        }
    }
}

/// <summary>
/// Load-time execution-world check: every world-bound provider in the
/// composition must share one world id. A split-world composition fails here
/// instead of running half-confined.
/// </summary>
/// <remarks>
/// 两次判定：apply 时对已挂载 provider 早拒；<see cref="Context.RunWhenReady"/>
/// 在启动 drain 里做全量枚举——组合全部挂载完成、开始服务之前的 preflight，
/// 晚于 guard 挂载的 world-bound provider 也逃不出判定。进程 authority
/// （ISubprocessRuntime）与已挂载的 IFileSystem 必须是 IWorldBound——
/// 不声明 world 的 provider 无法比对，按 fail closed 拒绝。
/// </remarks>
public sealed class ExecutionWorldGuardPlugin : Plugin
{
    /// <inheritdoc />
    public override IReadOnlyList<Type> Inject { get; } = [typeof(ISubprocessRuntime)];

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        VerifySingleWorld(context);
        context.RunWhenReady(() =>
        {
            VerifySingleWorld(context);
            return ValueTask.CompletedTask;
        });
    }

    private static void VerifySingleWorld(Context context)
    {
        var bound = new List<string>();
        foreach (var service in context.Registry.SnapshotServices())
        {
            if (!service.Published)
            {
                continue;
            }

            if (context.Registry.Get(service.Key) is IWorldBound provider)
            {
                bound.Add($"{service.Key.Name}={provider.WorldId}");
            }
        }

        var unbound = new List<string>();
        if (context.Registry.Get(typeof(ISubprocessRuntime)) is not IWorldBound)
        {
            unbound.Add(nameof(ISubprocessRuntime));
        }

        if (context.Get<IFileSystem>() is { } fs && fs is not IWorldBound)
        {
            unbound.Add(nameof(IFileSystem));
        }

        var distinct = bound.Select(entry => entry[(entry.IndexOf('=') + 1)..])
            .Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length > 1 || unbound.Count > 0)
        {
            var detail = string.Join(", ", bound);
            if (unbound.Count > 0)
            {
                detail += (detail.Length > 0 ? ", " : "") + string.Join(", ", unbound) + "=unbound";
            }

            throw new SandboxException(
                SandboxErrorCodes.SplitWorld,
                $"split execution world: {detail}");
        }
    }
}

/// <summary>
/// world-report 行：提供 <see cref="IExecutionWorldReport"/> 实时快照与
/// <see cref="IWorldAvailabilitySink"/>——缺能力的 consumer 在 fail closed
/// 之前先把禁用原因写进报告。要在 world 敏感 consumer 之前挂载。
/// </summary>
public sealed class WorldReportPlugin : Plugin
{
    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var report = new ExecutionWorldReport(context);
        context.Provide<IExecutionWorldReport>(report);
        context.Provide<IWorldAvailabilitySink>(report);
    }
}

/// <summary>
/// 实时报告实现：快照逐次从 Registry 重算（provider 清单、fiber 状态），
/// sink 记录进独立清单——fiber failure 只留 wrapper 摘要，结构化的
/// world 禁用原因只能由 consumer 自己先行写入。
/// </summary>
internal sealed class ExecutionWorldReport(Context context) : IExecutionWorldReport, IWorldAvailabilitySink
{
    private readonly object _gate = new();
    private readonly List<WorldConsumerEntry> _disabled = [];

    /// <inheritdoc />
    public void NoteUnavailable(string consumer, string? worldId, WorldCapabilities missing)
    {
        lock (_gate)
        {
            _disabled.Add(new WorldConsumerEntry(consumer, worldId, missing));
        }
    }

    /// <inheritdoc />
    public ExecutionWorldSnapshot Snapshot()
    {
        var providers = new List<WorldProviderEntry>();
        foreach (var service in context.Registry.SnapshotServices())
        {
            if (!service.Published)
            {
                continue;
            }

            if (context.Registry.Get(service.Key) is IWorldBound bound)
            {
                providers.Add(new WorldProviderEntry(service.Key.Name, bound.WorldId));
            }
        }

        var worldIds = providers.Select(p => p.WorldId).Distinct(StringComparer.Ordinal).ToArray();
        var capabilities = (context.Registry.Get(typeof(ISubprocessRuntime)) as IWorldCapabilities)
            ?.Capabilities ?? WorldCapabilities.None;
        var inactive = context.Registry.SnapshotFibers()
            .Where(f => f.Bucket is FiberBucket.Pending or FiberBucket.Failed)
            .Select(f => new WorldFiberEntry(
                f.FiberId,
                f.PluginTypeName,
                f.Bucket.ToString(),
                f.Bucket == FiberBucket.Failed
                    ? f.Failure?.Message
                    : f.Missing.Count == 0
                        ? "pending"
                        : "missing: " + string.Join(", ", f.Missing.Select(t => t.Name))))
            .ToArray();
        WorldConsumerEntry[] disabled;
        lock (_gate)
        {
            disabled = [.. _disabled];
        }

        return new ExecutionWorldSnapshot
        {
            WorldIds = worldIds,
            Capabilities = capabilities,
            Providers = providers,
            DisabledConsumers = disabled,
            InactiveFibers = inactive,
        };
    }
}
