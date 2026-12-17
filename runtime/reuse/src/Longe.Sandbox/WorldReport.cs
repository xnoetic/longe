using Cordis;

namespace Longe.Sandbox;

/// <summary>
/// 执行世界按进程 authority 声明的能力位。声明之外的能力一律视为不可用——
/// 能力判定 fail closed，宁可禁用 consumer 也不让工具静默落到未声明的路径上。
/// </summary>
[Flags]
public enum WorldCapabilities
{
    /// <summary>未声明任何可选能力。</summary>
    None = 0,

    /// <summary>世界能附着交互式 PTY（terminal consumer 需要）。</summary>
    Pty = 1,

    /// <summary>世界能为存活进程持有实时 stdin/stdout 管道（stdio LSP 等需要）。</summary>
    LivePipes = 2,
}

/// <summary>
/// 世界进程 authority 可选实现的能力声明（典型载体是
/// <c>ISubprocessRuntime</c>）。未实现本接口的世界按
/// <see cref="WorldCapabilities.None"/> 处理。
/// </summary>
public interface IWorldCapabilities
{
    /// <summary>本世界兑现的进程侧能力位。</summary>
    WorldCapabilities Capabilities { get; }
}

/// <summary>
/// consumer 在所选执行世界中缺必需能力时抛出：fiber 失败即显式禁用；
/// 抛出前经 <see cref="IWorldAvailabilitySink"/> 的先行记录让原因进入
/// world-report，而不是只剩 apply wrapper 的笼统消息。
/// </summary>
public sealed class WorldUnavailableException : Exception
{
    /// <summary>Creates the refusal.</summary>
    public WorldUnavailableException(string consumer, string? worldId, WorldCapabilities missing)
        : base($"world-unavailable: {consumer} requires {missing} but execution world "
               + $"'{worldId ?? "unbound"}' does not provide it; the consumer is disabled "
               + "instead of silently falling back to another world")
    {
        Consumer = consumer;
        WorldId = worldId;
        Missing = missing;
    }

    /// <summary>被拒的 consumer（row id 或插件名）。</summary>
    public string Consumer { get; }

    /// <summary>当时的世界 id；authority 未声明 world 时为 null。</summary>
    public string? WorldId { get; }

    /// <summary>缺失的能力位。</summary>
    public WorldCapabilities Missing { get; }
}

/// <summary>
/// consumer 的 world 能力闸：<paramref name="processAuthority"/> 未声明
/// <paramref name="needed"/> 全部能力时，先经 <see cref="IWorldAvailabilitySink"/>
/// 记录禁用原因再抛 <see cref="WorldUnavailableException"/>。authority 不传
/// <see cref="IWorldCapabilities"/> 即视为零能力。
/// </summary>
public static class WorldCapabilityGate
{
    /// <summary>校验能力；缺失时记录并抛出。</summary>
    public static void Require(
        Context context,
        object processAuthority,
        string consumer,
        WorldCapabilities needed)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(processAuthority);
        var caps = (processAuthority as IWorldCapabilities)?.Capabilities ?? WorldCapabilities.None;
        var missing = needed & ~caps;
        if (missing == WorldCapabilities.None)
        {
            return;
        }

        var worldId = (processAuthority as IWorldBound)?.WorldId;
        context.Get<IWorldAvailabilitySink>()?.NoteUnavailable(consumer, worldId, missing);
        throw new WorldUnavailableException(consumer, worldId, missing);
    }
}

/// <summary>world-bound provider 的一条登记：服务键与其 WorldId。</summary>
public sealed record WorldProviderEntry(string ServiceKey, string WorldId);

/// <summary>被 world 能力闸禁用的 consumer 登记。</summary>
public sealed record WorldConsumerEntry(string Consumer, string? WorldId, WorldCapabilities Missing);

/// <summary>启动后仍未激活的 fiber 登记（pending 附缺失依赖、failed 附失败摘要）。</summary>
public sealed record WorldFiberEntry(string FiberId, string PluginType, string Bucket, string? Detail);

/// <summary>
/// world-report 的一次性快照：组合内全部 world-bound provider、按进程
/// authority 声明的能力位、被禁用的 consumer 与未激活 fiber。
/// </summary>
public sealed class ExecutionWorldSnapshot
{
    /// <summary>全部 provider 的 distinct WorldId；健康组合恰好一个。</summary>
    public required IReadOnlyList<string> WorldIds { get; init; }

    /// <summary>进程 authority 声明的能力位；未声明即 <see cref="WorldCapabilities.None"/>。</summary>
    public required WorldCapabilities Capabilities { get; init; }

    /// <summary>当前发布的 world-bound provider 清单。</summary>
    public required IReadOnlyList<WorldProviderEntry> Providers { get; init; }

    /// <summary>经 sink 结构化上报的禁用 consumer（含缺失能力与 world id）。</summary>
    public required IReadOnlyList<WorldConsumerEntry> DisabledConsumers { get; init; }

    /// <summary>快照时刻仍未激活的 fiber（含非 world 原因——如实列出，由读者判读）。</summary>
    public required IReadOnlyList<WorldFiberEntry> InactiveFibers { get; init; }
}

/// <summary>world-report 行提供的组合级执行世界报告（实时视图，每次调用重算）。</summary>
public interface IExecutionWorldReport
{
    /// <summary>取当前组合的执行世界快照。</summary>
    ExecutionWorldSnapshot Snapshot();
}

/// <summary>
/// consumer 禁用原因的结构化上报 sink；与 <see cref="IExecutionWorldReport"/>
/// 由 world-report 行的同一实例提供。
/// </summary>
public interface IWorldAvailabilitySink
{
    /// <summary>记录一次能力缺失禁用；在抛出 <see cref="WorldUnavailableException"/> 之前调用。</summary>
    void NoteUnavailable(string consumer, string? worldId, WorldCapabilities missing);
}
