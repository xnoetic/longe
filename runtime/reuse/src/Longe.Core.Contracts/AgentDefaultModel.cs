namespace Longe.Core;

/// <summary>A complete provider/model/effort selection.</summary>
public sealed record ModelSelection
{
    /// <summary>Creates a selection.</summary>
    public ModelSelection(string provider, string model, string? reasoningEffort = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        Provider = provider;
        Model = model;
        ReasoningEffort = reasoningEffort;
    }

    /// <summary>Gets the provider route.</summary>
    public string Provider { get; }

    /// <summary>Gets the model id.</summary>
    public string Model { get; }

    /// <summary>Gets the optional reasoning effort.</summary>
    public string? ReasoningEffort { get; }
}

/// <summary>
/// The shared default-model service. Agent entry points read it only when the
/// session has no local selection; updates affect only subsequently created
/// Agents. The service performs no catalog validation and never reads secrets:
/// request-time availability failures belong to the LLM adapter.
/// </summary>
public interface IAgentDefaultModel
{
    /// <summary>Reads the effective selection as a detached snapshot.</summary>
    ValueTask<ModelSelection> CurrentSelectionAsync(CancellationToken cancellation = default);

    /// <summary>
    /// Saves a complete user selection. Returns <see langword="false"/> when no
    /// Settings provider is mounted (an explicit no-op).
    /// </summary>
    ValueTask<bool> SaveSelectionAsync(ModelSelection selection, CancellationToken cancellation = default);
}

/// <summary>配置化部署路由的模型选择记录（dsh headless/SDK/AgentLoop 的 configured resume）。</summary>
public static class AgentModelSelectionExtensions
{
    /// <summary>
    /// 合并部署配置声明的路由与会话已保存的显式 effort（dsh <c>applyConfiguredRoute</c>）：
    /// 配置省略 effort 且 provider/model 与当前已知选择相同时保留已保存的显式 effort，
    /// 路由改变时省略的 effort 回落到 adapter 默认。纯函数，不追加事件。
    /// </summary>
    /// <param name="configured">部署配置声明的选择。</param>
    /// <param name="previous">会话当前已知的选择（<see cref="IAgent.CurrentModelSelectionAsync"/>）。</param>
    /// <returns>应当记录为 <c>model/selection</c> 的选择。</returns>
    public static ModelSelection MergeConfiguredRoute(ModelSelection configured, ModelSelection? previous)
    {
        ArgumentNullException.ThrowIfNull(configured);
        return configured.ReasoningEffort is null
            && previous is { ReasoningEffort: { } savedEffort }
            && previous.Provider == configured.Provider
            && previous.Model == configured.Model
                ? new ModelSelection(configured.Provider, configured.Model, savedEffort)
                : configured;
    }

    /// <summary>
    /// 把配置化 resume 的部署路由记录为 durable <c>model/selection</c>：在 Agent setup 回调中
    /// 调用，使部署路由替换恢复会话已保存的选择；合并规则见 <see cref="MergeConfiguredRoute"/>。
    /// 与已记录选择相同时 <see cref="IAgent.SelectModelAsync"/> 不追加事件。
    /// </summary>
    /// <param name="agent">尚未发布或已发布的目标 Agent。</param>
    /// <param name="configured">部署配置声明的选择。</param>
    /// <param name="cancellation">读取当前选择的协作取消。</param>
    public static async ValueTask SelectConfiguredRouteAsync(
        this IAgent agent,
        ModelSelection configured,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(configured);
        var previous = await agent.CurrentModelSelectionAsync(cancellation).ConfigureAwait(false);
        await agent.SelectModelAsync(MergeConfiguredRoute(configured, previous)).ConfigureAwait(false);
    }
}
