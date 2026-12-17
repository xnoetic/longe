using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>Whether one pending tool call may overlap sibling calls.</summary>
public enum ToolExecutionMode
{
    /// <summary>The call runs alone and forms an ordering barrier.</summary>
    Exclusive,

    /// <summary>The call may overlap other explicitly parallel calls.</summary>
    Parallel,
}

/// <summary>Optional execution metadata attached to one tool registration.</summary>
public sealed record ToolRegistrationOptions
{
    /// <summary>
    /// Classifies validated JSON arguments for sibling-call overlap. Only an
    /// explicit <see langword="true"/> selects <see cref="ToolExecutionMode.Parallel"/>.
    /// </summary>
    public Func<JsonElement, bool>? IsConcurrencySafe { get; init; }

    /// <summary>
    /// Cooperative deadline declared by the tool definition. When set, the
    /// execution pipeline stops awaiting the body after this duration and
    /// settles a structured <see cref="ToolFailureCodes.ToolTimeout"/> failure;
    /// caller cancellation is never misclassified as a timeout.
    /// </summary>
    public TimeSpan? CooperativeDeadline { get; init; }

    /// <summary>
    /// 从已归一的参数与成功 JSON result 派生受限 presentation facts。registry 绑定
    /// exact call identity；返回 <see langword="null"/> 表示 generic card。
    /// </summary>
    public Func<JsonElement, JsonElement, IReadOnlyList<ToolPresentationContent>?>? PresentResult { get; init; }

    /// <summary>
    /// 从已归一的参数与成功 JSON result 派生持久展示 metadata（上游
    /// <c>presentationMeta</c>）：落盘为 tool/result 顶层 <c>meta</c> 字段并随
    /// wire 投递给 client，模型不可见；返回 <see langword="null"/> 或 <c>default(JsonElement)</c>
    ///（Undefined，对应上游返回 undefined）表示不挂 meta。
    /// </summary>
    public Func<JsonElement, JsonElement, JsonElement?>? ResultMeta { get; init; }

    /// <summary>
    /// 按已验证 JSON 参数判定本调用在宿主中断后是否可安全重跑（#649 F2）。
    /// 只有显式返回 <see langword="true"/> 才具备可重放资格并随 <c>tool/call</c> 的
    /// <c>replay: \"safe\"</c> 落盘；<see langword="false"/>、谓词缺席与判定抛错
    /// 一律 fail closed 为不可重放。这是重复执行不引入额外效果的幂等能力声明，
    /// 不构成执行授权：声明后仍须完整走过既有权限与审批流水线，恢复重跑前还要
    /// 重新核对 stable <see cref="ToolImplementationIdentity"/>。
    /// </summary>
    public Func<JsonElement, bool>? IsReplaySafe { get; init; }

    /// <summary>
    /// 注册方显式声明的跨进程稳定重放身份（#649 F2，managed/MCP 工具用）。
    /// 由注册方以可复算的包/方法/连接指纹与非秘密 config 指纹构造；delegate/closure
    /// 与进程内瞬时值不得充当身份。旧日志无此字段即不可自动重放，缺席不等于匹配。
    /// </summary>
    public ToolReplayIdentity? ReplayIdentity { get; init; }

    /// <summary>
    /// 注册方 Cordis fiber 身份（<c>context.FiberId</c>），由 <c>context.RegisterTool</c>
    /// 等 scope-owned 助手写入；注册时拿不到 fiber 身份（如 root context 或未通过助手直接调用）
    /// 时为 <see langword="null"/>。
    /// 只用于进程内工具归属查询（<c>IToolRegistry.DescribeRegistrations</c>），
    /// 不写入 <c>tool/call</c> 等持久事件、不进入模型可见载荷。
    /// </summary>
    public string? RegistrantFiberId { get; init; }

    /// <summary>
    /// 步骤期准入条件（上游 <c>when</c>）。缺席即无条件参与。存在时，只有经
    /// <see cref="IToolRegistry.ResolveCatalogAsync"/> 为一个提议步骤求值并返回
    /// <see langword="true"/> 的 lease 才包含该注册；不带准入上下文的
    /// <see cref="IToolRegistry.AcquireCatalog"/>（步骤外调用）一律不包含条件注册。
    /// <see cref="IToolRegistry.GetDeclarations"/> 等诊断视图仍列出它。
    /// </summary>
    public ToolActivationCondition? When { get; init; }
}

internal sealed class ToolRequestIdentity
{
    internal ToolRequestIdentity()
    {
    }
}

/// <summary>
/// Revocable request authority shared by prompt assembly and later tool execution。The
/// context is bound once to an exact catalog lease、scope、owner and request identity；
/// component values are single-assignment and are cleared when the Agent revokes the request。
/// </summary>
public sealed class ToolInvocationContext
{
    private sealed class UseLease(ToolInvocationContext owner) : IDisposable
    {
        private ToolInvocationContext? _owner = owner;

        public void Dispose()
            => Interlocked.Exchange(ref _owner, null)?.ReleaseUse();
    }

    private readonly object _gate = new();
    private readonly Dictionary<object, object> _items = new(ReferenceEqualityComparer.Instance);
    private readonly ToolRequestIdentity _requestIdentity;
    private IToolCatalogLease? _catalogLease;
    private AgentPipelineScope? _scope;
    private AgentOwnerToken? _owner;
    private TaskCompletionSource? _revocation;
    private int _activeUses;
    private bool _revoked;

    internal ToolInvocationContext(
        IToolCatalogLease catalogLease,
        AgentPipelineScope? scope,
        AgentOwnerToken? owner,
        ToolRequestIdentity requestIdentity)
    {
        ArgumentNullException.ThrowIfNull(catalogLease);
        ArgumentNullException.ThrowIfNull(requestIdentity);
        if (catalogLease.IsDisposed
            || !ReferenceEquals(catalogLease.Scope, scope)
            || !ReferenceEquals(catalogLease.Owner, owner)
            || owner is not null && !owner.IsActive)
        {
            throw new ArgumentException(
                "Invocation context authority must match one live exact catalog lease、scope and owner。",
                nameof(catalogLease));
        }

        _catalogLease = catalogLease;
        _scope = scope;
        _owner = owner;
        _requestIdentity = requestIdentity;
    }

    /// <summary>Whether the owning Agent has revoked this request authority。</summary>
    public bool IsRevoked
    {
        get
        {
            lock (_gate)
            {
                return _revoked;
            }
        }
    }

    /// <summary>Publishes one opaque process-local component value exactly once。</summary>
    /// <param name="key">Reference-identity key owned by the publishing component。</param>
    /// <param name="value">Trusted request-scoped value；the context owns only reference release。</param>
    public void Publish(object key, object value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_revoked, this);
            if (!_items.TryAdd(key, value))
            {
                throw new InvalidOperationException(
                    "A request component cannot replace an existing publication under the same exact key。");
            }
        }
    }

    /// <summary>Reads one live value previously published under the exact reference key。</summary>
    /// <typeparam name="T">Expected value type。</typeparam>
    /// <param name="key">Reference-identity key。</param>
    /// <param name="value">Typed value when present and compatible。</param>
    /// <returns>Whether a compatible live value was found；revoked contexts always return false。</returns>
    public bool TryGet<T>(object key, out T? value) where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            if (!_revoked
                && _items.TryGetValue(key, out var found)
                && found is T typed)
            {
                value = typed;
                return true;
            }
        }

        value = null;
        return false;
    }

    /// <summary>Creates a call bound to this exact live request authority。</summary>
    /// <param name="callId">Correlation id supplied by the model or nested runtime。</param>
    /// <param name="name">Requested tool name。</param>
    /// <param name="argumentsJson">Exact JSON argument text。</param>
    /// <param name="scope">Dispatch scope within the bound request scope。</param>
    /// <param name="owner">Optional exact owner；defaults to the scope owner。</param>
    /// <returns>A request-bound immutable call。</returns>
    public ToolCall CreateCall(
        string callId,
        string name,
        string argumentsJson,
        AgentPipelineScope? scope = null,
        AgentOwnerToken? owner = null,
        string? parentCallId = null)
        => new(
            callId,
            name,
            argumentsJson,
            scope,
            owner,
            this,
            _requestIdentity,
            parentCallId);

    internal ToolRequestIdentity RequestIdentity => _requestIdentity;

    internal bool IsBoundTo(
        IToolCatalogLease catalogLease,
        AgentPipelineScope? scope,
        AgentOwnerToken? owner,
        ToolRequestIdentity requestIdentity)
    {
        lock (_gate)
        {
            return !_revoked
                && MatchesAuthorityLocked(catalogLease, scope, owner, requestIdentity);
        }
    }

    internal void ValidateCallAuthority(
        AgentPipelineScope? scope,
        AgentOwnerToken? owner,
        ToolRequestIdentity requestIdentity)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_revoked, this);
            if (!ReferenceEquals(_requestIdentity, requestIdentity)
                || !ReferenceEquals(_owner, owner)
                || !IsWithin(scope, _scope))
            {
                throw new ArgumentException(
                    "Tool call authority does not match the exact invocation request。",
                    nameof(requestIdentity));
            }
        }
    }

    internal IDisposable AcquireUse(
        IToolCatalogLease catalogLease,
        AgentPipelineScope? scope,
        AgentOwnerToken? owner,
        ToolRequestIdentity requestIdentity)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_revoked, this);
            if (!MatchesAuthorityLocked(catalogLease, scope, owner, requestIdentity)
                || owner is not null && !owner.IsActive)
            {
                throw new InvalidOperationException(
                    "Invocation context does not match the sealed request authority。");
            }

            _activeUses++;
            return new UseLease(this);
        }
    }

    internal ValueTask RevokeAsync(ToolRequestIdentity requestIdentity)
    {
        Task? pending = null;
        lock (_gate)
        {
            if (!ReferenceEquals(_requestIdentity, requestIdentity))
            {
                throw new InvalidOperationException(
                    "Only the exact owning request may revoke an invocation context。");
            }

            if (!_revoked)
            {
                _revoked = true;
                if (_activeUses == 0)
                {
                    ClearLocked();
                }
                else
                {
                    _revocation = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            pending = _revocation?.Task;
        }

        return pending is null ? ValueTask.CompletedTask : new ValueTask(pending);
    }

    private void ReleaseUse()
    {
        TaskCompletionSource? completed = null;
        lock (_gate)
        {
            if (--_activeUses < 0)
            {
                throw new InvalidOperationException("Invocation context use count underflow。");
            }

            if (_revoked && _activeUses == 0)
            {
                ClearLocked();
                completed = _revocation;
                _revocation = null;
            }
        }

        completed?.TrySetResult();
    }

    private bool MatchesAuthorityLocked(
        IToolCatalogLease catalogLease,
        AgentPipelineScope? scope,
        AgentOwnerToken? owner,
        ToolRequestIdentity requestIdentity)
        => ReferenceEquals(_catalogLease, catalogLease)
            && ReferenceEquals(_scope, scope)
            && ReferenceEquals(_owner, owner)
            && ReferenceEquals(_requestIdentity, requestIdentity);

    private void ClearLocked()
    {
        _items.Clear();
        _catalogLease = null;
        _scope = null;
        _owner = null;
    }

    private static bool IsWithin(
        AgentPipelineScope? candidate,
        AgentPipelineScope? expected)
    {
        if (expected is null)
        {
            return candidate is null;
        }

        for (var current = candidate; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, expected))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// 一次恢复期 replay 资格检查的结论快照（#649）。<see cref="Replayable"/> 仅为
/// 能力事实——同名注册当前仍声明可重放且稳定实现身份与 durable 记录一致；
/// 它不是执行授权，也不证明结果相同。
/// </summary>
public sealed class ToolReplayInspection
{
    /// <summary>构造一次重放资格检查的快照。</summary>
    /// <param name="replayable">当前注册是否仍声明该调用可重放。</param>
    /// <param name="identityMatch">
    /// durable 记录的稳定实现身份与当前注册身份是否一致（同域缺失为一致，
    /// 任一不对称或字段漂移即不一致）。
    /// </param>
    /// <param name="reason">机器可读的拒绝原因；<paramref name="replayable"/> 为 true 时必须为 <see langword="null"/>。</param>
    public ToolReplayInspection(bool replayable, bool identityMatch, string? reason)
    {
        if (replayable && reason is not null)
        {
            throw new ArgumentException(
                "A replayable inspection cannot carry a rejection reason.",
                nameof(reason));
        }

        if (!replayable && reason is null)
        {
            throw new ArgumentNullException(
                nameof(reason),
                "A non-replayable inspection must state its rejection reason.");
        }

        if (replayable && !identityMatch)
        {
            throw new ArgumentException(
                "A replayable inspection requires a matching implementation identity.",
                nameof(identityMatch));
        }

        Replayable = replayable;
        IdentityMatch = identityMatch;
        Reason = reason;
    }

    /// <summary>该调用在当前注册下是否可重跑。</summary>
    public bool Replayable { get; }

    /// <summary>
    /// durable 记录与当前注册各身份域是否一致：双缺失为该域一致，任一不对称
    /// 或字段漂移即不一致。
    /// </summary>
    public bool IdentityMatch { get; }

    /// <summary>给恢复计划的稳定拒绝原因；永不携带模型内容。</summary>
    public string? Reason { get; }

    /// <summary><see cref="IToolRegistry.InspectReplay"/> 产出的机器可读拒绝原因。</summary>
    public static class Reasons
    {
        /// <summary>可见目录里没有注册能解析该 recorded 名。</summary>
        public const string UnknownTool = "UNKNOWN_TOOL";

        /// <summary>recorded 参数不是有效调用对象（解析或 JSON Schema 验证失败）。</summary>
        public const string InvalidArguments = "INVALID_ARGUMENTS";

        /// <summary>
        /// durable 记录未声明 <c>replay: "safe"</c>（字段缺席或旧日志），或当前谓词
        /// 缺席/返回 <see langword="false"/>/抛出——保守缺省。
        /// </summary>
        public const string NotDeclaredReplaySafe = "NOT_DECLARED_REPLAY_SAFE";

        /// <summary>
        /// durable 记录携带的 replay 值落在封闭词表之外——未知值不授资格。
        /// </summary>
        public const string ReplayValueUnknown = "REPLAY_VALUE_UNKNOWN";

        /// <summary>
        /// 当前注册的稳定身份与 durable 记录不一致——实现已被替换；复用的名字
        /// 不等于同一实现。
        /// </summary>
        public const string ImplementationMismatch = "IMPLEMENTATION_MISMATCH";

        /// <summary>
        /// 任一侧（durable 记录或当前注册）缺少可核验的稳定实现身份——包括旧日志
        /// 无身份字段、managed/MCP 未声明 replayIdentity、或一方缺席。双 null 绝不
        /// 构成一致，缺席即不可重放。
        /// </summary>
        public const string MissingStableIdentity = "MISSING_STABLE_IDENTITY";
    }
}

/// <summary>One model-declared tool call before argument parsing.</summary>
public sealed class ToolCall
{
    /// <summary>Creates a call with its exact model-provided argument JSON.</summary>
    /// <param name="callId">Correlation id supplied by the model.</param>
    /// <param name="name">Requested tool name.</param>
    /// <param name="argumentsJson">Exact JSON text supplied for the arguments.</param>
    /// <param name="scope">Scope used to resolve the visible registration.</param>
    /// <param name="owner">
    /// Optional explicit runtime authority. When a scope already carries an
    /// owner, this value must be that exact token.
    /// </param>
    public ToolCall(
        string callId,
        string name,
        string argumentsJson,
        AgentPipelineScope? scope = null,
        AgentOwnerToken? owner = null,
        string? parentCallId = null)
        : this(
            callId,
            name,
            argumentsJson,
            scope,
            owner,
            invocationContext: null,
            requestIdentity: null,
            parentCallId)
    {
    }

    internal ToolCall(
        string callId,
        string name,
        string argumentsJson,
        AgentPipelineScope? scope,
        AgentOwnerToken? owner,
        ToolInvocationContext? invocationContext,
        ToolRequestIdentity? requestIdentity,
        string? parentCallId)
    {
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(argumentsJson);
        if (parentCallId?.Length > 256)
        {
            throw new ArgumentOutOfRangeException(nameof(parentCallId));
        }
        if ((invocationContext is null) != (requestIdentity is null))
        {
            throw new ArgumentException(
                "Invocation context and request identity must be supplied together。",
                nameof(invocationContext));
        }

        CallId = callId;
        Name = name;
        ArgumentsJson = argumentsJson;
        Scope = scope;
        if (owner is not null
            && scope?.Owner is not null
            && !ReferenceEquals(owner, scope.Owner))
        {
            throw new ArgumentException(
                "owner must match the dispatch scope owner",
                nameof(owner));
        }

        Owner = owner ?? scope?.Owner;
        if (invocationContext is not null)
        {
            invocationContext.ValidateCallAuthority(
                Scope,
                Owner,
                requestIdentity!);
        }

        InvocationContext = invocationContext;
        RequestIdentity = requestIdentity;
        ParentCallId = parentCallId;
    }

    /// <summary>Correlation id supplied by the model.</summary>
    public string CallId { get; }

    /// <summary>Requested tool name.</summary>
    public string Name { get; }

    /// <summary>Exact JSON text supplied for the arguments.</summary>
    public string ArgumentsJson { get; }

    /// <summary>Scope used to resolve the visible registration.</summary>
    public AgentPipelineScope? Scope { get; }

    /// <summary>Exact process-local owner initiating this call, when present.</summary>
    public AgentOwnerToken? Owner { get; }

    /// <summary>Exact request-scoped trusted context, when supplied by the request assembler。</summary>
    public ToolInvocationContext? InvocationContext { get; }

    /// <summary>明确 nested dispatch 时所属的父调用 id。</summary>
    public string? ParentCallId { get; }

    internal ToolRequestIdentity? RequestIdentity { get; }
}

/// <summary>Detached identity and parsed arguments for one pipeline execution.</summary>
public sealed class ToolExecution
{
    private readonly JsonElement _arguments;
    private readonly WeakReference<ResolvedToolRegistration>? _registration;

    /// <summary>Creates a detached execution snapshot.</summary>
    /// <param name="call">The model-declared call.</param>
    /// <param name="arguments">Parsed arguments, or the raw JSON text as a JSON string when parsing failed.</param>
    /// <param name="cancellation">The caller-owned cancellation token captured for this execution.</param>
    public ToolExecution(
        ToolCall call,
        JsonElement arguments,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        CallId = call.CallId;
        Name = call.Name;
        Scope = call.Scope;
        Owner = call.Owner;
        InvocationContext = call.InvocationContext;
        RequestIdentity = call.RequestIdentity;
        ParentCallId = call.ParentCallId;
        _arguments = arguments.Clone();
        Cancellation = cancellation;
    }

    internal ToolExecution(
        ToolCall call,
        JsonElement arguments,
        CancellationToken cancellation,
        ResolvedToolRegistration? registration)
        : this(call, arguments, cancellation)
    {
        if (registration is not null)
        {
            _registration = new WeakReference<ResolvedToolRegistration>(registration);
        }
    }

    /// <summary>Correlation id supplied by the model.</summary>
    public string CallId { get; }

    /// <summary>Requested tool name.</summary>
    public string Name { get; }

    /// <summary>Scope used to resolve the tool.</summary>
    public AgentPipelineScope? Scope { get; }

    /// <summary>
    /// Authoritative session identity inherited from <see cref="Scope"/> when bound to a real session;
    /// <see langword="null"/> when invoked outside a session (#1286).
    /// </summary>
    public SessionId? SessionId => Scope?.SessionId;

    /// <summary>Exact process-local owner captured before pipeline dispatch.</summary>
    public AgentOwnerToken? Owner { get; }

    /// <summary>Exact request-scoped trusted context captured before pipeline dispatch。</summary>
    public ToolInvocationContext? InvocationContext { get; }

    /// <summary>明确 nested dispatch 时所属的父调用 id。</summary>
    public string? ParentCallId { get; }

    internal ToolRequestIdentity? RequestIdentity { get; }

    /// <summary>Caller-owned cancellation captured before any pipeline listener runs.</summary>
    public CancellationToken Cancellation { get; }

    /// <summary>Detached parsed arguments.</summary>
    public JsonElement Arguments => _arguments.Clone();

    /// <summary>
    /// registry 从授权 catalog view 绑定的 exact 注册快照；pre、execute 与 post
    /// 使用同一代函数和元数据，不受后续同名刷新影响。未解析或外部构造的 execution
    /// 返回 <see langword="null"/>。只保留弱引用，流水线完成后不延长旧函数的寿命；
    /// 外部调用方不能为 execution 伪造此绑定。
    /// </summary>
    public ResolvedToolRegistration? Registration => _registration?.TryGetTarget(out var target) == true ? target : null;
}

/// <summary>
/// Mutable around-dispatch state. Wrappers may replace only
/// <see cref="CancellationToken"/> before invoking their continuation.
/// </summary>
public sealed class ToolDispatch
{
    /// <summary>Creates dispatch state for one prepared execution.</summary>
    /// <param name="execution">Immutable call identity and arguments.</param>
    /// <param name="cancellationToken">Initial caller cancellation.</param>
    public ToolDispatch(ToolExecution execution, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(execution);
        Execution = execution;
        CancellationToken = cancellationToken;
    }

    /// <summary>Immutable call identity and arguments.</summary>
    public ToolExecution Execution { get; }

    /// <summary>Cancellation observed by the terminal tool body.</summary>
    public CancellationToken CancellationToken { get; set; }
}

/// <summary>Stable machine-readable failure attached to a tool outcome.</summary>
public sealed class ToolFailure
{
    /// <summary>Creates a failure.</summary>
    /// <param name="code">Stable failure code.</param>
    /// <param name="message">Model-visible failure message.</param>
    /// <param name="info">Optional durable error identity; never enters model-visible content.</param>
    public ToolFailure(string code, string message, ToolFailureInfo? info = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentException.ThrowIfNullOrEmpty(message);
        Code = code;
        Message = message;
        Info = info;
    }

    /// <summary>Stable failure code.</summary>
    public string Code { get; }

    /// <summary>Model-visible failure message.</summary>
    public string Message { get; }

    /// <summary>
    /// Optional durable error identity, written as the <c>tool/result</c> event's
    /// top-level <c>error</c> field. Readers drop it while materializing the
    /// message, so <see cref="ToolFailureInfo.Reason"/> can carry user-facing
    /// detail without leaking into the model context.
    /// </summary>
    public ToolFailureInfo? Info { get; }
}

/// <summary>
/// Durable error identity of a failed tool outcome (上游 ToolErrorInfo)：只出现在
/// <c>tool/result</c> 事件数据的 <c>error</c> 字段，与模型可见正文分离。
/// </summary>
public sealed class ToolFailureInfo
{
    /// <summary>Creates an error identity.</summary>
    /// <param name="name">Error identity name (e.g. the throwing error class name).</param>
    /// <param name="code">Stable machine-routable error code.</param>
    /// <param name="reason">Optional user-facing detail; durable projections preserve it but model-facing content never includes it.</param>
    /// <param name="invocation">
    /// 该失败的两轴调用证据（#1029）：execution certainty / delivery / business / retry
    /// 处置 / dispatch 阶段与观察来源 / 关联 operation 与 boundary。缺席表示失败来源
    /// 未提供证据，读者必须按保守缺省解释（不得把缺席当作「未执行」）。这是唯一权威
    /// 字段——不另建调用证据账本。
    /// </param>
    public ToolFailureInfo(
        string name,
        string code,
        string? reason = null,
        ToolInvocationEvidence? invocation = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(code);
        Name = name;
        Code = code;
        Reason = reason;
        Invocation = invocation;
    }

    /// <summary>Error identity name.</summary>
    public string Name { get; }

    /// <summary>Stable machine-routable error code.</summary>
    public string Code { get; }

    /// <summary>Optional raw user-facing detail kept outside model content.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; }

    /// <summary>
    /// 该失败的两轴调用证据（#1029）。缺席表示未提供证据；三个轴（执行确定性、交付、
    /// 业务终态）与重试处置都在这一个对象内，R04/诊断只需读它即可恢复关联与状态。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolInvocationEvidence? Invocation { get; }
}

/// <summary>Stable failure codes produced by the tool pipeline and by synthetic open-turn closers.</summary>
public static class ToolFailureCodes
{
    /// <summary>The requested name does not resolve to a visible tool.</summary>
    public const string UnknownTool = "UNKNOWN_TOOL";

    /// <summary>The model arguments are not a valid invocation object.</summary>
    public const string InvalidArguments = "INVALID_ARGS";

    /// <summary>工具输出的呈现投影失败。</summary>
    public const string InvalidToolOutput = "INVALID_TOOL_OUTPUT";

    /// <summary>The tool body or an execution pipeline stage failed.</summary>
    public const string ToolError = "TOOL_ERROR";

    /// <summary>A dispatched call was canceled.</summary>
    public const string Aborted = "ABORTED";

    /// <summary>A declared call was canceled before its body started.</summary>
    public const string AbortedBeforeDispatch = "ABORTED_BEFORE_DISPATCH";

    /// <summary>Pre-execute policy or a monotonic guard denied the call.</summary>
    public const string Denied = "DENIED";

    /// <summary>Approval or question provider was missing, threw, or unloaded.</summary>
    public const string Unavailable = "UNAVAILABLE";

    /// <summary>Post-execute policy blocked the settled result.</summary>
    public const string Blocked = "BLOCKED";

    /// <summary>The body exceeded its declared cooperative deadline.</summary>
    public const string ToolTimeout = "TOOL_TIMEOUT";

    /// <summary>
    /// 合成闭合：assistant 请求的 call 在崩溃或 fork 截断前没有写出 <c>tool/call</c>
    /// （上游 <c>repair.ts</c> 的 TOOL_NOT_STARTED）。session 不变量据此豁免它缺少的前置
    /// <c>tool/call</c>。
    /// </summary>
    public const string ToolNotStarted = "TOOL_NOT_STARTED";

    /// <summary>合成闭合：<c>tool/call</c> 已记录，但没有 durable 结果（上游 TOOL_OUTCOME_UNKNOWN）。</summary>
    public const string ToolOutcomeUnknown = "TOOL_OUTCOME_UNKNOWN";
}

/// <summary>
/// Detached model-facing outcome for one tool call. Success outcomes may
/// carry immutable <see cref="AdditionalContexts"/> destined for the next-step
/// inbox and a <see cref="ConcludesTurn"/> stop signal; failure outcomes carry
/// legal contexts but can never conclude the turn — the factory surface makes
/// a concluding failure unrepresentable.
/// </summary>
public sealed class ToolExecutionOutcome
{
    private readonly JsonElement _value;

    private ToolExecutionOutcome(
        string callId,
        string name,
        JsonElement value,
        ToolFailure? failure,
        IReadOnlyList<InboxMessage>? additionalContexts,
        bool concludesTurn,
        ToolPresentationMetadata? presentation,
        JsonElement? meta = null)
    {
        if (failure is not null && concludesTurn)
        {
            throw new ArgumentException(
                "A failed tool outcome cannot conclude the turn.",
                nameof(concludesTurn));
        }

        CallId = callId;
        Name = name;
        _ = ToolContentResult.Read(value);
        _value = value.Clone();
        Failure = failure;
        AdditionalContexts = ToolExecutionOutcome.SnapshotContexts(additionalContexts);
        ConcludesTurn = concludesTurn;
        Presentation = presentation;
        Meta = meta?.Clone();
    }

    internal static IReadOnlyList<InboxMessage> SnapshotContexts(IReadOnlyList<InboxMessage>? contexts)
    {
        var copy = contexts?.ToArray() ?? [];
        foreach (var context in copy)
        {
            if (context is null || !context.Source.IsProducerContext || context.Identity is not null)
                throw new ArgumentException("Tool contexts must carry producer context attribution without user identity.", nameof(contexts));
        }
        return Array.AsReadOnly(copy);
    }

    /// <summary>Correlation id supplied by the model.</summary>
    public string CallId { get; }

    /// <summary>Resolved tool name.</summary>
    public string Name { get; }

    /// <summary>Detached JSON value returned to the model.</summary>
    public JsonElement Value => _value.Clone();

    /// <summary>Failure details, or <see langword="null"/> for success.</summary>
    public ToolFailure? Failure { get; }

    /// <summary>Whether this outcome represents a failure.</summary>
    public bool IsError => Failure is not null;

    /// <summary>
    /// Immutable contexts queued for the next-step inbox, in source order
    /// (outcome contexts first, post-decision contexts appended).
    /// </summary>
    public IReadOnlyList<InboxMessage> AdditionalContexts { get; }

    /// <summary>获取仅供 committed UI replay 使用的受限 presentation metadata。</summary>
    public ToolPresentationMetadata? Presentation { get; }

    /// <summary>持久到 tool/result 顶层 <c>meta</c> 字段的 opaque 展示 metadata（上游 FsReadMeta 类）；模型不可见。</summary>
    public JsonElement? Meta { get; }

    /// <summary>
    /// Whether this successful outcome closes the turn once its whole batch
    /// committed and the inbox drained. Always <see langword="false"/> for
    /// failures and synthetic aborted outcomes.
    /// </summary>
    public bool ConcludesTurn { get; }

    /// <summary>Creates a successful outcome for an execution.</summary>
    /// <param name="execution">Owning execution.</param>
    /// <param name="value">Lossless JSON result.</param>
    /// <param name="additionalContexts">Optional contexts for the next-step inbox.</param>
    /// <param name="concludesTurn">Whether the success concludes the turn.</param>
    /// <returns>A detached successful outcome.</returns>
    public static ToolExecutionOutcome Success(
        ToolExecution execution,
        JsonElement value,
        IReadOnlyList<InboxMessage>? additionalContexts = null,
        bool concludesTurn = false)
    {
        ArgumentNullException.ThrowIfNull(execution);
        return new(execution.CallId, execution.Name, value, failure: null, additionalContexts, concludesTurn, presentation: null);
    }

    /// <summary>Creates a failed outcome for an execution.</summary>
    /// <param name="execution">Owning execution.</param>
    /// <param name="code">Stable failure code.</param>
    /// <param name="message">Model-visible failure message.</param>
    /// <param name="additionalContexts">Legal contexts preserved for the next-step inbox.</param>
    /// <param name="info">Optional durable error identity for the <c>tool/result</c> <c>error</c> field.</param>
    /// <returns>A detached failed outcome that cannot conclude the turn.</returns>
    public static ToolExecutionOutcome Failed(
        ToolExecution execution,
        string code,
        string message,
        IReadOnlyList<InboxMessage>? additionalContexts = null,
        ToolFailureInfo? info = null)
    {
        ArgumentNullException.ThrowIfNull(execution);
        var value = JsonSerializer.SerializeToElement(new { message });
        return new(execution.CallId, execution.Name, value, new ToolFailure(code, message, info), additionalContexts, concludesTurn: false, presentation: null);
    }

    /// <summary>Appends contexts after this outcome's own, preserving every other field.</summary>
    /// <param name="appended">Contexts appended in source order.</param>
    /// <returns>A new outcome with the merged context list.</returns>
    public ToolExecutionOutcome WithAdditionalContexts(IReadOnlyList<InboxMessage>? appended)
        => new(CallId, Name, _value, Failure, [.. AdditionalContexts, .. appended ?? []], ConcludesTurn, Presentation, Meta);

    /// <summary>替换模型可见正文，保留失败身份、上下文和回合结论。</summary>
    /// <param name="value">Replacement JSON value.</param>
    /// <param name="appended">Contexts appended after the preserved outcome contexts.</param>
    /// <returns>A new outcome with the replaced value.</returns>
    public ToolExecutionOutcome WithReplacement(JsonElement value, IReadOnlyList<InboxMessage>? appended)
        => new(CallId, Name, value, Failure, [.. AdditionalContexts, .. appended ?? []], ConcludesTurn, presentation: null, Meta);

    /// <summary>附加持久 meta 展示 metadata，保留其他字段。</summary>
    /// <param name="meta">opaque JSON metadata（上游 presentationMeta）。</param>
    /// <returns>携带 meta 的新 outcome。</returns>
    public ToolExecutionOutcome WithMeta(JsonElement meta)
        => new(CallId, Name, _value, Failure, AdditionalContexts, ConcludesTurn, Presentation, meta);

    /// <summary>附加已由 registry 绑定调用身份的 presentation metadata。</summary>
    /// <param name="presentation">受限、不可变的 metadata。</param>
    /// <returns>保留模型结果与执行语义的新 outcome。</returns>
    public ToolExecutionOutcome WithPresentation(ToolPresentationMetadata presentation)
        => new(CallId, Name, _value, Failure, AdditionalContexts, ConcludesTurn, presentation);

    /// <summary>Projects the exact immutable JSON snapshot onto Microsoft.Extensions.AI content.</summary>
    /// <returns>A correlated function result.</returns>
    public FunctionResultContent ToFunctionResult()
    {
        return new FunctionResultContent(CallId, _value.Clone())
        {
            AdditionalProperties = Failure is null ? null : new AdditionalPropertiesDictionary
            { [FailureProperty] = JsonSerializer.SerializeToElement(new { code = Failure.Code, message = Failure.Message }) },
        };
    }

    /// <summary>保存在 durable result 上的真实 failure attribution；不从结果正文猜错误。</summary>
    public const string FailureProperty = "longe.tool.failure";
}

/// <summary>Kind of pre-execute policy decision.</summary>
public enum ToolPreDecisionKind
{
    /// <summary>Continue to monotonic guards and dispatch.</summary>
    Allow,

    /// <summary>Reject the call before dispatch.</summary>
    Deny,

    /// <summary>Request approval; absent approval support fails closed.</summary>
    Ask,
}

/// <summary>Decision returned by the pre-execute waterfall.</summary>
public sealed class ToolPreDecision
{
    private ToolPreDecision(ToolPreDecisionKind kind, string? reason, ToolFailureInfo? info = null, IReadOnlyDictionary<string, string>? displayReason = null)
    {
        Kind = kind;
        Reason = reason;
        Info = info;
        DisplayReason = displayReason;
    }

    /// <summary>Continue to monotonic guards and dispatch.</summary>
    public static ToolPreDecision Allow { get; } = new(ToolPreDecisionKind.Allow, null);

    /// <summary>Decision kind.</summary>
    public ToolPreDecisionKind Kind { get; }

    /// <summary>Denial or approval reason, when supplied.</summary>
    public string? Reason { get; }

    /// <summary>
    /// Optional durable error identity attached to a denial (上游 deny 的 <c>decision.info</c>)；
    /// 出现在 <c>tool/result</c> 的 <c>error</c> 字段，不进入模型可见正文。
    /// </summary>
    public ToolFailureInfo? Info { get; }

    /// <summary>本地化展示文案（locale → text），仅随 Ask 透传到审批请求，不进审计。</summary>
    public IReadOnlyDictionary<string, string>? DisplayReason { get; }

    /// <summary>Creates a denial.</summary>
    /// <param name="reason">Reason returned to the model.</param>
    /// <param name="info">Optional durable error identity (e.g. an auto-review denial).</param>
    /// <returns>A denial decision.</returns>
    public static ToolPreDecision Deny(string reason, ToolFailureInfo? info = null) =>
        new(ToolPreDecisionKind.Deny, RequireReason(reason), info);

    /// <summary>Creates an approval request.</summary>
    /// <param name="reason">Optional reason shown to an approval provider.</param>
    /// <param name="displayReason">Optional localized display text (locale → text); never persisted.</param>
    /// <returns>An approval-request decision.</returns>
    public static ToolPreDecision Ask(string? reason = null, IReadOnlyDictionary<string, string>? displayReason = null) =>
        new(
            ToolPreDecisionKind.Ask,
            string.IsNullOrWhiteSpace(reason) ? null : reason,
            displayReason: displayReason);

    private static string RequireReason(string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        return reason;
    }
}

/// <summary>Kind of post-execute policy decision.</summary>
public enum ToolPostDecisionKind
{
    /// <summary>Keep the settled outcome.</summary>
    Accept,

    /// <summary>Replace the successful JSON value.</summary>
    Replace,

    /// <summary>Replace the outcome with a policy failure.</summary>
    Block,
}

/// <summary>
/// Accept 与 Replace 追加上下文。Block 只允许拦截策略提供的上下文，不保留工具的结论。
/// </summary>
public sealed class ToolPostDecision
{
    private readonly JsonElement? _replacement;

    private ToolPostDecision(
        ToolPostDecisionKind kind,
        JsonElement? replacement,
        string? reason,
        IReadOnlyList<InboxMessage>? additionalContexts,
        ToolFailureInfo? info = null)
    {
        Kind = kind;
        _replacement = replacement?.Clone();
        Reason = reason;
        AdditionalContexts = ToolExecutionOutcome.SnapshotContexts(additionalContexts);
        Info = info;
    }

    /// <summary>Keeps the settled outcome unchanged.</summary>
    public static ToolPostDecision Accept { get; } =
        new(ToolPostDecisionKind.Accept, null, null, null);

    /// <summary>接受原结果，并在原有上下文后追加消息。</summary>
    /// <param name="additionalContexts">Contexts appended in source order.</param>
    /// <returns>An accepting decision with contexts.</returns>
    public static ToolPostDecision AcceptWith(IReadOnlyList<InboxMessage>? additionalContexts) =>
        new(ToolPostDecisionKind.Accept, null, null, additionalContexts);

    /// <summary>Decision kind.</summary>
    public ToolPostDecisionKind Kind { get; }

    /// <summary>Detached replacement JSON when <see cref="Kind"/> is Replace.</summary>
    public JsonElement? Replacement => _replacement?.Clone();

    /// <summary>Block reason when <see cref="Kind"/> is Block.</summary>
    public string? Reason { get; }

    /// <summary>Optional durable error identity attached to a <see cref="ToolPostDecisionKind.Block"/> decision.</summary>
    public ToolFailureInfo? Info { get; }

    /// <summary>决策附带的上下文。Block 时只有此列表会交给下一步。</summary>
    public IReadOnlyList<InboxMessage> AdditionalContexts { get; }

    /// <summary>Creates a value replacement.</summary>
    /// <param name="value">Replacement JSON value. For failed outcomes this only rewrites the
    /// model-visible projection (e.g. <c>{message}</c>); the durable failure identity is preserved.</param>
    /// <param name="additionalContexts">Contexts appended after the preserved outcome contexts.</param>
    /// <returns>A replacement decision.</returns>
    public static ToolPostDecision Replace(
        JsonElement value,
        IReadOnlyList<InboxMessage>? additionalContexts = null) =>
        new(ToolPostDecisionKind.Replace, value, null, additionalContexts);

    /// <summary>拦截原结果及其上下文，向模型反馈原因。</summary>
    public static ToolPostDecision Block(string reason, ToolFailureInfo? info = null)
        => Block(reason, info, null);

    /// <summary>拦截原结果，仅向下一步交付拦截策略的上下文。</summary>
    /// <param name="reason">返回给模型的反馈。</param>
    /// <param name="info">写入 <c>tool/result.error</c> 的可选错误身份。</param>
    /// <param name="additionalContexts">由拦截策略提供的说明。</param>
    public static ToolPostDecision Block(string reason, ToolFailureInfo? info, IReadOnlyList<InboxMessage>? additionalContexts)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        return new(ToolPostDecisionKind.Block, null, reason, additionalContexts, info);
    }
}

/// <summary>
/// A per-scope visibility restriction applied to tools contributed by strictly
/// broader layers（dsh <c>ctx.tools.restrict</c>）：allow 只保留点名工具，deny
/// 移除点名工具；本 scope 及更窄子层自己的注册豁免。列表在注册时快照。
/// </summary>
public sealed class ToolRestriction
{
    /// <summary>Creates a restriction;至少给一个方向。</summary>
    /// <param name="allow">Exact allow-list（可为空列表 = 拒绝全部更宽层工具）。</param>
    /// <param name="deny">Exact deny-list。</param>
    /// <param name="bindExactOwner">把安全边界绑定到 exact Owner/Session，跨 pipeline rebind 且过滤全部层的工具；默认保持普通 scope 限制语义。</param>
    public ToolRestriction(IReadOnlyList<string>? allow = null, IReadOnlyList<string>? deny = null, bool bindExactOwner = false)
    {
        if (allow is null && deny is null)
        {
            throw new ArgumentException(
                "restrict requires `allow` and/or `deny`; an absent filter is a no-op.",
                nameof(allow));
        }

        BindExactOwner = bindExactOwner;
        Allow = Snapshot(allow, nameof(allow));
        Deny = Snapshot(deny, nameof(deny));
    }

    /// <summary>是否对同一个 exact Owner/Session 的全部 pipeline generation 保持限制。</summary>
    public bool BindExactOwner { get; }

    /// <summary>Exact allow-list；非 null 时只有点名工具可见（空列表拒绝全部）。</summary>
    public IReadOnlyList<string>? Allow { get; }

    /// <summary>Exact deny-list；点名工具被移除。</summary>
    public IReadOnlyList<string>? Deny { get; }

    private static IReadOnlyList<string>? Snapshot(IReadOnlyList<string>? names, string parameter)
    {
        if (names is null)
        {
            return null;
        }

        var snapshot = names.ToArray();
        if (snapshot.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("restriction names must be non-empty", parameter);
        }

        if (snapshot.Distinct(StringComparer.Ordinal).Count() != snapshot.Length)
        {
            throw new ArgumentException("restriction names must be unique", parameter);
        }

        return Array.AsReadOnly(snapshot);
    }
}

/// <summary>A monotonic policy check that may deny but cannot force-allow a call.</summary>
/// <param name="execution">Prepared execution.</param>
/// <returns>A denial reason, or <see langword="null"/> to abstain.</returns>
public delegate string? ToolGuard(ToolExecution execution);

/// <summary>Typed around listener for the pre-execute policy waterfall.</summary>
/// <param name="execution">The immutable prepared execution.</param>
/// <param name="next">Continuation for the next listener or terminal policy.</param>
/// <returns>The policy decision returned by the downstream chain.</returns>
public delegate ValueTask<ToolPreDecision> ToolPreExecuteListener(
    ToolExecution execution,
    Func<ValueTask<ToolPreDecision>> next);

/// <summary>Typed around listener for the tool dispatch waterfall.</summary>
/// <param name="dispatch">Mutable dispatch state for this execution.</param>
/// <param name="next">Continuation for the next listener or tool body.</param>
/// <returns>The normalized execution outcome returned by the downstream chain.</returns>
public delegate ValueTask<ToolExecutionOutcome> ToolExecuteListener(
    ToolDispatch dispatch,
    Func<ValueTask<ToolExecutionOutcome>> next);

/// <summary>Typed around listener for the post-execute policy waterfall.</summary>
/// <param name="execution">The immutable prepared execution.</param>
/// <param name="outcome">The settled outcome before post processing.</param>
/// <param name="next">Continuation for the next listener or terminal acceptance.</param>
/// <returns>The post-execute decision returned by the downstream chain.</returns>
public delegate ValueTask<ToolPostDecision> ToolPostExecuteListener(
    ToolExecution execution,
    ToolExecutionOutcome outcome,
    Func<ValueTask<ToolPostDecision>> next);

/// <summary>One detached final tool result proposed for durable handoff.</summary>
public sealed class ToolResultCandidate
{
    /// <summary>Creates a candidate with its exact dispatch lifecycle state.</summary>
    /// <param name="execution">The immutable prepared execution.</param>
    /// <param name="outcome">The detached final outcome proposed for delivery.</param>
    /// <param name="wasDispatched">Whether the call entered the tools/execute pipeline.</param>
    public ToolResultCandidate(
        ToolExecution execution,
        ToolExecutionOutcome outcome,
        bool wasDispatched)
    {
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(outcome);
        Execution = execution;
        Outcome = outcome;
        WasDispatched = wasDispatched;
    }

    /// <summary>The immutable prepared execution.</summary>
    public ToolExecution Execution { get; }

    /// <summary>The detached final outcome proposed for delivery.</summary>
    public ToolExecutionOutcome Outcome { get; }

    /// <summary>Whether the call entered the tools/execute pipeline.</summary>
    public bool WasDispatched { get; }
}

/// <summary>Awaited policy for one detached final tool outcome before durable handoff.</summary>
/// <param name="candidate">The outcome and exact dispatch lifecycle proposed for delivery.</param>
/// <returns>Completion of policy validation; failures reject the outcome.</returns>
public delegate ValueTask ToolResultPolicy(ToolResultCandidate candidate);

/// <summary>
/// Always-run terminal cleanup for one companion-owned result lifecycle.
/// </summary>
/// <param name="candidate">The settled outcome whose dispatch bookkeeping must be released.</param>
/// <returns>Completion of terminal cleanup.</returns>
public delegate ValueTask ToolResultTerminalCleanup(ToolResultCandidate candidate);

/// <summary>Typed notification listener for one detached final tool outcome.</summary>
/// <param name="execution">The immutable prepared execution.</param>
/// <param name="outcome">The detached final outcome delivered to the model.</param>
/// <returns>Completion of observer work; failures are contained by the registry.</returns>
public delegate ValueTask ToolResultListener(
    ToolExecution execution,
    ToolExecutionOutcome outcome);

/// <summary>Durable handoff for declarations and model-ordered outcomes.</summary>
public interface IToolBatchSink
{
    /// <summary>Accepts one call declaration before its body starts.</summary>
    /// <param name="call">Resolved call snapshot with its exact catalog revision and implementation identity.</param>
    /// <returns>Completion of the durable handoff.</returns>
    ValueTask CallDeclaredAsync(ResolvedToolCall call);

    /// <summary>Accepts one final outcome in model declaration order.</summary>
    /// <param name="outcome">Detached final outcome.</param>
    /// <returns>Completion of the durable handoff.</returns>
    ValueTask OutcomeReadyAsync(ToolExecutionOutcome outcome);
}
