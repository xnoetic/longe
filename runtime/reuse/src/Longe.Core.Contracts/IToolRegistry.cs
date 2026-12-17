using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>
/// Resolves scoped model-visible tools and runs the ordered execution pipeline.
/// </summary>
public interface IToolRegistry
{
    /// <summary>Returns detached declarations visible from one scope (live/diagnostic view).</summary>
    /// <param name="scope">Viewing scope, or <see langword="null"/> for global visibility.</param>
    /// <returns>Declarations sorted by ordinal tool name.</returns>
    IReadOnlyList<ToolSchemaSnapshot> GetDeclarations(AgentPipelineScope? scope = null);

    /// <summary>
    /// Returns the effective registration for every tool name visible from one scope,
    /// resolved with the same layering as <see cref="GetDeclarations"/> (process-global
    /// layer plus the scope chain, with masks and restrictions applied). Each descriptor
    /// carries the registrant fiber identity and the exact owning layer so a caller can
    /// attribute a visible tool to the plugin/fiber that contributed it. This is a
    /// read-only diagnostic view: it never mutates the registry and never touches the
    /// durable <c>tool/call</c> payload.
    /// </summary>
    /// <param name="scope">Viewing scope, or <see langword="null"/> for global visibility.</param>
    /// <returns>Descriptors sorted by ordinal tool name.</returns>
    IReadOnlyList<ToolRegistrationDescriptor> DescribeRegistrations(AgentPipelineScope? scope = null);

    /// <summary>
    /// Acquires a lease over visible tool declarations and active revisions for a caller
    /// outside a model step. Registrations carrying <see cref="ToolRegistrationOptions.When"/>
    /// are never part of such a lease（上游 <c>executable()</c> 无 toolSet 时排除条件注册）。
    /// </summary>
    /// <param name="scope">Viewing scope, or <see langword="null"/> for global visibility.</param>
    /// <param name="owner">Optional initiating owner token.</param>
    /// <returns>A disposable catalog lease.</returns>
    IToolCatalogLease AcquireCatalog(
        AgentPipelineScope? scope = null,
        AgentOwnerToken? owner = null);

    /// <summary>
    /// 为一个提议步骤解析步骤准入（上游 <c>ctx.tools.resolve()</c>）：对本 scope 可见的每个条件
    /// 注册按名称序求值恰一次，返回只含无条件注册与条件为 <see langword="true"/> 的注册的
    /// lease。该 lease 同时决定本步的声明、prompt 段、Native 派发、PTC 绑定与嵌套调用；同步
    /// 重试复用它，步骤的工具批次结算后由调用方 dispose。取消或任一条件抛错时不发布部分结果；
    /// 抛错包装为 <see cref="ToolActivationException"/>。求值期间被移除或替换的条件注册不会被
    /// 迟到的条件结果复活。缺省实现退回 <see cref="AcquireCatalog"/>（不含任何条件注册）。
    /// </summary>
    /// <param name="activation">准备本步的 Agent 与已捕获的模型选择。</param>
    /// <param name="scope">Viewing scope, or <see langword="null"/> for global visibility.</param>
    /// <param name="owner">Optional initiating owner token.</param>
    /// <param name="cancellation">步骤准备的取消信号。</param>
    /// <returns>本步的准入 lease。</returns>
    ValueTask<IToolCatalogLease> ResolveCatalogAsync(
        ToolActivationContext activation,
        AgentPipelineScope? scope = null,
        AgentOwnerToken? owner = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(activation);
        cancellation.ThrowIfCancellationRequested();
        return ValueTask.FromResult(AcquireCatalog(scope, owner));
    }

    /// <summary>Prepares a transactional batch of tool publications in the global or supplied scope layer.</summary>
    /// <param name="entries">Publication entries in the batch.</param>
    /// <param name="scope">Owning visibility scope, or <see langword="null"/> for global.</param>
    /// <param name="options">Batch publication options (e.g. atomic replacement token).</param>
    /// <returns>An uncommitted publication handle.</returns>
    IToolBatchPublicationHandle PrepareBatch(
        IReadOnlyList<ToolPublicationEntry> entries,
        AgentPipelineScope? scope = null,
        ToolPublicationOptions? options = null);

    /// <summary>Registers a single tool in the global or supplied scope layer.</summary>
    /// <param name="tool">The tool to register.</param>
    /// <param name="scope">Owning visibility scope, or <see langword="null"/> for global.</param>
    /// <param name="options">Execution metadata not exposed to the model.</param>
    /// <returns>A subscription that removes this exact registration.</returns>
    IDisposable Register(
        AIFunction tool,
        AgentPipelineScope? scope = null,
        ToolRegistrationOptions? options = null);

    /// <summary>
    /// Installs a tombstone that removes one tool name from this scope subtree's
    /// visible declarations, catalog leases, revisions, and sealed views until the
    /// exact registration is disposed. This is registration-layer masking, not a
    /// runtime permission guard: a masked name resolves as unknown for new catalogs
    /// while leases acquired before the mask stay frozen.
    /// </summary>
    /// <param name="scope">Exact owning scope layer; masks are never global.</param>
    /// <param name="toolName">Tool name hidden from this layer and its descendants.</param>
    /// <returns>A subscription that removes this exact mask and nothing else.</returns>
    /// <exception cref="InvalidOperationException">
    /// The same layer already masks or positively registers <paramref name="toolName"/>.
    /// </exception>
    IDisposable MaskTool(AgentPipelineScope scope, string toolName);

    /// <summary>
    /// Registers a per-scope restriction filtering tools contributed by strictly
    /// broader layers（dsh <c>ctx.tools.restrict</c>）：本 scope 自身及更窄子层
    /// 的注册豁免，注册后新增的更宽层工具同样被过滤。
    /// </summary>
    /// <param name="scope">Owning visibility scope; 拒绝 implicit global scope。</param>
    /// <param name="restriction">允许/拒绝过滤。</param>
    /// <returns>A subscription that lifts this exact restriction.</returns>
    IDisposable RestrictTool(AgentPipelineScope scope, ToolRestriction restriction);

    /// <summary>Registers a monotonic guard in the global or supplied scope layer.</summary>
    /// <param name="scope">Owning visibility scope, or <see langword="null"/> for global.</param>
    /// <param name="guard">Guard to register.</param>
    /// <returns>A subscription that removes this exact guard.</returns>
    IDisposable RegisterGuard(AgentPipelineScope? scope, ToolGuard guard);

    /// <summary>Registers a scope-filtered pre-execute policy listener.</summary>
    /// <param name="scope">Visible scope, or <see langword="null"/> for every call.</param>
    /// <param name="listener">Typed around listener.</param>
    /// <param name="prepend">Whether to run before existing listeners.</param>
    /// <returns>A subscription that removes this listener.</returns>
    IDisposable RegisterPreExecuteListener(
        AgentPipelineScope? scope,
        ToolPreExecuteListener listener,
        bool prepend = false);

    /// <summary>Registers a scope-filtered around-dispatch listener.</summary>
    /// <param name="scope">Visible scope, or <see langword="null"/> for every call.</param>
    /// <param name="listener">Typed around listener.</param>
    /// <param name="prepend">Whether to run before existing listeners.</param>
    /// <returns>A subscription that removes this listener.</returns>
    IDisposable RegisterExecuteListener(
        AgentPipelineScope? scope,
        ToolExecuteListener listener,
        bool prepend = false);

    /// <summary>Registers a scope-filtered post-execute policy listener.</summary>
    /// <param name="scope">Visible scope, or <see langword="null"/> for every call.</param>
    /// <param name="listener">Typed around listener.</param>
    /// <param name="prepend">Whether to run before existing listeners.</param>
    /// <returns>A subscription that removes this listener.</returns>
    IDisposable RegisterPostExecuteListener(
        AgentPipelineScope? scope,
        ToolPostExecuteListener listener,
        bool prepend = false);

    /// <summary>Registers a scope-filtered awaited final-outcome policy.</summary>
    /// <param name="scope">Visible scope, or <see langword="null"/> for every call.</param>
    /// <param name="policy">Policy that must complete before durable handoff.</param>
    /// <param name="prepend">Whether to run before existing policies.</param>
    /// <returns>A subscription that removes this exact policy.</returns>
    IDisposable RegisterResultPolicy(
        AgentPipelineScope? scope,
        ToolResultPolicy policy,
        bool prepend = false);

    /// <summary>Registers an awaited result policy with always-run terminal cleanup.</summary>
    /// <param name="scope">Visible scope, or <see langword="null"/> for every call.</param>
    /// <param name="policy">Policy that validates the companion-owned result relationship.</param>
    /// <param name="terminalCleanup">Cleanup that releases dispatch bookkeeping exactly once.</param>
    /// <param name="prepend">Whether to run the policy before existing policies.</param>
    /// <returns>A subscription that removes the policy and its terminal cleanup together.</returns>
    IDisposable RegisterResultCompanion(
        AgentPipelineScope? scope,
        ToolResultPolicy policy,
        ToolResultTerminalCleanup terminalCleanup,
        bool prepend = false);

    /// <summary>Registers a scope-filtered final-outcome observer.</summary>
    /// <param name="scope">Visible scope, or <see langword="null"/> for every call.</param>
    /// <param name="listener">Typed observer listener.</param>
    /// <param name="prepend">Whether to run before existing listeners.</param>
    /// <returns>A subscription that removes this listener.</returns>
    IDisposable RegisterResultListener(
        AgentPipelineScope? scope,
        ToolResultListener listener,
        bool prepend = false);

    /// <summary>Classifies a pending call against a sealed catalog view.</summary>
    /// <param name="call">Pending model call.</param>
    /// <param name="view">The sealed catalog view bound to the calling step.</param>
    /// <returns>Parallel only when the visible tool explicitly opts in.</returns>
    ToolExecutionMode Classify(ToolCall call, ISealedToolCatalogView view);

    /// <summary>
    /// 恢复期的只读双重校验缝（#649 F2 → #650/#651 消费）：核对 durable tool/call
    /// 的 replay 声明，对已验证参数重新判定当前注册仍声明可重放，并比较 durable
    /// 与当前的稳定实现身份。日志未声明 safe、未知 replay 词表、缺注册、谓词
    /// 缺席/false/抛错、schema 验证失败、任一身份侧缺席或漂移一律 fail closed；
    /// 本接口只检查资格，不授予执行权——重跑仍须完整走过权限与审批流水线。
    /// </summary>
    /// <param name="callName">日志中记录的工具名。</param>
    /// <param name="argumentsJson">日志中记录的原始参数 JSON。</param>
    /// <param name="recordedReplay">durable tool/call 中的 replay 字段值（缺席为 <see langword="null"/>）。</param>
    /// <param name="recordedIdentity">
    /// durable WASM <see cref="ToolCallEventData.Implementation"/>。与当前注册的同名域
    /// 独立判定：双 null 为该域一致，仅一侧持有或字段漂移即不一致。
    /// </param>
    /// <param name="recordedReplayIdentity">
    /// durable <see cref="ToolCallEventData.ReplayIdentity"/>（managed/MCP）；判定规则
    /// 同上。两侧任意一边（record 或 registration）全无稳定身份即
    /// <see cref="ToolReplayInspection.Reasons.MissingStableIdentity"/> 拒绝。
    /// </param>
    /// <param name="scope">重放判定的可见 scope，<see langword="null"/> 为全局层。</param>
    /// <returns>重放资格快照；<see cref="ToolReplayInspection.Replayable"/> 为 false 时不得自动重跑。</returns>
    ToolReplayInspection InspectReplay(
        string callName,
        string argumentsJson,
        string? recordedReplay,
        ToolImplementationIdentity? recordedIdentity,
        ToolReplayIdentity? recordedReplayIdentity,
        AgentPipelineScope? scope = null);

    /// <summary>Executes one model-declared batch against a sealed catalog view with bounded body concurrency.</summary>
    /// <param name="calls">Calls in model declaration order.</param>
    /// <param name="view">The sealed catalog view bound to the calling step.</param>
    /// <param name="maxParallelism">Maximum overlapping parallel tool bodies.</param>
    /// <param name="sink">
    /// Optional durable declaration/outcome handoff。批次中途因取消或内部失败抛出时，
    /// 已经被 <see cref="IToolBatchSink.OutcomeReadyAsync"/> 接受的 outcome 就是已提交的
    /// partial 结果（dsh <c>ToolBatchExecutionError.partial</c>），调用方据此保留其 additionalContexts。
    /// </param>
    /// <param name="cancellation">Caller cancellation for the batch.</param>
    /// <returns>Final outcomes in model declaration order.</returns>
    ValueTask<IReadOnlyList<ToolExecutionOutcome>> ExecuteBatchAsync(
        IReadOnlyList<ToolCall> calls,
        ISealedToolCatalogView view,
        int maxParallelism,
        IToolBatchSink? sink = null,
        CancellationToken cancellation = default);
}
