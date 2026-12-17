using System.Text.Json;
using Longe.Core;

namespace Longe.Session.Projection;

/// <summary>
/// Erased projection unit. Registry and cache fold through this type.
/// Compatibility is the tuple
/// (<see cref="Key"/>, <see cref="StateVersion"/>, state CLR type, view CLR type,
/// state schema CLR type, view schema CLR type, <see cref="IncludeInSummary"/>) — never delegate names.
/// </summary>
public abstract class ProjectionDefinition
{
    private protected ProjectionDefinition(string key, int stateVersion, bool clientVisible)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentOutOfRangeException.ThrowIfNegative(stateVersion);
        Key = key;
        StateVersion = stateVersion;
        IsClientVisible = clientVisible;
    }

    /// <summary>Gets the projection key this unit owns.</summary>
    public string Key { get; }

    /// <summary>Gets the cache-invalidation version for this unit's state shape.</summary>
    public int StateVersion { get; }

    /// <summary>Gets whether this unit publishes a client wire view.</summary>
    public bool IsClientVisible { get; }

    /// <summary>
    /// 会话摘要（会话列表行的 projection hints）是否携带本单元（上游 <c>wire.summary</c>，缺省
    /// <see langword="true"/>）。随日志增长的大视图（turnOutline、sessionStats、todos 等）或
    /// 宿主常量声明 <see langword="false"/>：它们只出现在打开会话的完整快照里。只有 client-visible
    /// 单元才可能进入摘要键集；host-only 单元的该值不起作用。同 key 的共享注册必须声明一致。
    /// </summary>
    public bool IncludeInSummary { get; init; } = true;

    /// <summary>
    /// Whether <paramref name="other"/> may share this key. Same
    /// <see cref="StateVersion"/> alone is not enough.
    /// </summary>
    public bool IsCompatibleWith(ProjectionDefinition other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Key == other.Key
            && StateVersion == other.StateVersion
            && StateClrType == other.StateClrType
            && ViewClrType == other.ViewClrType
            && StateSchemaClrType == other.StateSchemaClrType
            && ViewSchemaClrType == other.ViewSchemaClrType
            && IncludeInSummary == other.IncludeInSummary;
    }

    internal abstract Type StateClrType { get; }

    internal abstract Type? ViewClrType { get; }

    internal abstract Type StateSchemaClrType { get; }

    internal abstract Type? ViewSchemaClrType { get; }

    internal abstract object InitCore(SessionHeader header);

    internal abstract object ApplyCore(object state, SessionEvent sessionEvent);

    internal abstract JsonElement SerializeState(object state);

    internal abstract object ParseStateCore(JsonElement json);

    internal abstract object? ComputeView(object state);

    internal abstract JsonElement SerializeViewCore(object? view);

    internal abstract bool RawViewsEqualCore(object? left, object? right);
}

/// <summary>Host-only unit: checkpointed and readable via <c>StateOf</c>, never wired.</summary>
/// <typeparam name="TState">Immutable/readonly fold state. Callers must not mutate borrowed instances.</typeparam>
public sealed class ProjectionDefinition<TState> : ProjectionDefinition
    where TState : class
{
    private readonly IProjectionSchema<TState> _stateSchema;
    private readonly Func<SessionHeader, TState> _init;
    private readonly Func<TState, SessionEvent, TState> _apply;

    /// <summary>Creates a host-only unit.</summary>
    public ProjectionDefinition(
        string key,
        int stateVersion,
        IProjectionSchema<TState> stateSchema,
        Func<SessionHeader, TState> init,
        Func<TState, SessionEvent, TState> apply)
        : base(key, stateVersion, clientVisible: false)
    {
        _stateSchema = stateSchema ?? throw new ArgumentNullException(nameof(stateSchema));
        _init = init ?? throw new ArgumentNullException(nameof(init));
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));
    }

    /// <summary>Gets the state before any event is folded for one exact session lifecycle.</summary>
    /// <param name="header">The exact immutable header owned by that session lifecycle.</param>
    public TState Init(SessionHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        return _init(header);
    }

    /// <summary>Applies one event. Unrelated events must return the same instance.</summary>
    public TState Apply(TState state, SessionEvent sessionEvent)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(sessionEvent);
        return _apply(state, sessionEvent);
    }

    /// <summary>Parses persisted state through <c>stateSchema</c>.</summary>
    public TState ParseState(JsonElement json) => _stateSchema.Parse(json);

    internal override Type StateClrType => typeof(TState);

    internal override Type? ViewClrType => null;

    internal override Type StateSchemaClrType => _stateSchema.GetType();

    internal override Type? ViewSchemaClrType => null;

    internal override object InitCore(SessionHeader header) => Init(header);

    internal override object ApplyCore(object state, SessionEvent sessionEvent)
        => Apply((TState)state, sessionEvent);

    internal override JsonElement SerializeState(object state)
        => _stateSchema.Serialize((TState)state);

    internal override object ParseStateCore(JsonElement json) => ParseState(json);

    internal override object? ComputeView(object state) => ThrowNoView<object?>();

    internal override JsonElement SerializeViewCore(object? view) => ThrowNoView<JsonElement>();

    internal override bool RawViewsEqualCore(object? left, object? right) => ThrowNoView<bool>();

    private T ThrowNoView<T>()
        => throw new InvalidOperationException(
            $"session projection \"{Key}\" is host-only and has no client view");
}

/// <summary>Client-visible unit: independent state and view schemas.</summary>
/// <typeparam name="TState">Immutable/readonly fold state. Callers must not mutate borrowed instances.</typeparam>
/// <typeparam name="TView">Client wire value.</typeparam>
public sealed class ProjectionDefinition<TState, TView> : ProjectionDefinition
    where TState : class
{
    private readonly IProjectionSchema<TState> _stateSchema;
    private readonly IProjectionSchema<TView> _viewSchema;
    private readonly Func<SessionHeader, TState> _init;
    private readonly Func<TState, SessionEvent, TState> _apply;
    private readonly Func<TState, TView> _view;

    /// <summary>Creates a client-visible unit.</summary>
    public ProjectionDefinition(
        string key,
        int stateVersion,
        IProjectionSchema<TState> stateSchema,
        Func<SessionHeader, TState> init,
        Func<TState, SessionEvent, TState> apply,
        IProjectionSchema<TView> viewSchema,
        Func<TState, TView> view)
        : base(key, stateVersion, clientVisible: true)
    {
        _stateSchema = stateSchema ?? throw new ArgumentNullException(nameof(stateSchema));
        _viewSchema = viewSchema ?? throw new ArgumentNullException(nameof(viewSchema));
        _init = init ?? throw new ArgumentNullException(nameof(init));
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));
        _view = view ?? throw new ArgumentNullException(nameof(view));
    }

    /// <summary>Gets the state before any event is folded for one exact session lifecycle.</summary>
    /// <param name="header">The exact immutable header owned by that session lifecycle.</param>
    public TState Init(SessionHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        return _init(header);
    }

    /// <summary>Applies one event. Unrelated events must return the same instance.</summary>
    public TState Apply(TState state, SessionEvent sessionEvent)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(sessionEvent);
        return _apply(state, sessionEvent);
    }

    /// <summary>
    /// Maps state to the raw client view before schema validation or serialization.
    /// Object-valued views must reuse their reference across internal-only state
    /// changes when those changes should stay out of the change feed.
    /// </summary>
    public TView View(TState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return _view(state);
    }

    /// <summary>Parses persisted state through <c>stateSchema</c>.</summary>
    public TState ParseState(JsonElement json) => _stateSchema.Parse(json);

    /// <summary>Parses a client view through <c>viewSchema</c>.</summary>
    public TView ParseView(JsonElement json) => _viewSchema.Parse(json);

    /// <summary>Validates and serializes one already-computed raw client view.</summary>
    public JsonElement SerializeView(TView view) => _viewSchema.Serialize(view);

    /// <summary>
    /// Compares two raw views using the .NET counterpart of JavaScript
    /// <c>Object.is</c>: reference types other than <see cref="string"/> use
    /// <see cref="object.ReferenceEquals(object?, object?)"/>, while strings and
    /// value types use <see cref="EqualityComparer{T}.Default"/>. Default
    /// floating-point equality, like <c>Object.is</c>, treats NaN as equal to
    /// itself; unlike <c>Object.is</c>, it treats positive and negative zero as equal.
    /// </summary>
    /// <param name="left">The previous raw view.</param>
    /// <param name="right">The current raw view.</param>
    /// <returns><see langword="true"/> when the change feed should treat them as identical.</returns>
    public bool RawViewsEqual(TView left, TView right)
        => typeof(TView) == typeof(string) || typeof(TView).IsValueType
            ? EqualityComparer<TView>.Default.Equals(left, right)
            : ReferenceEquals(left, right);

    internal override Type StateClrType => typeof(TState);

    internal override Type? ViewClrType => typeof(TView);

    internal override Type StateSchemaClrType => _stateSchema.GetType();

    internal override Type? ViewSchemaClrType => _viewSchema.GetType();

    internal override object InitCore(SessionHeader header) => Init(header);

    internal override object ApplyCore(object state, SessionEvent sessionEvent)
        => Apply((TState)state, sessionEvent);

    internal override JsonElement SerializeState(object state)
        => _stateSchema.Serialize((TState)state);

    internal override object ParseStateCore(JsonElement json) => ParseState(json);

    internal override object? ComputeView(object state) => _view((TState)state);

    internal override JsonElement SerializeViewCore(object? view)
        => _viewSchema.Serialize(view is null ? default! : (TView)view);

    internal override bool RawViewsEqualCore(object? left, object? right)
        => RawViewsEqual(
            left is null ? default! : (TView)left,
            right is null ? default! : (TView)right);
}

/// <summary>One unit's persisted checkpoint row (internal state, never a client view).</summary>
public sealed class ProjectionCheckpointRow
{
    /// <summary>Creates a checkpoint row.</summary>
    public ProjectionCheckpointRow(int ver, SessionSeqCursor seq, JsonElement val)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ver);
        Ver = ver;
        Seq = seq;
        Val = val.Clone();
    }

    /// <summary>Gets the unit <see cref="ProjectionDefinition.StateVersion"/> at fold time.</summary>
    public int Ver { get; }

    /// <summary>Gets the watermark of the last event folded into <see cref="Val"/>.</summary>
    public SessionSeqCursor Seq { get; }

    /// <summary>Gets the detached JSON state.</summary>
    public JsonElement Val { get; }
}

/// <summary>Monotonic physical projection-cache format. Old schemas are dropped, never migrated.</summary>
public static class ProjectionCacheFormat
{
    /// <summary>
    /// Current cache file format. Bump when the on-disk record shape changes;
    /// existing files are discarded and rebuilt from the session log.
    /// </summary>
    public const int Version = 6;
}

/// <summary>
/// Log identity a cache record is bound to: the #65 header fields besides the
/// outer <see cref="SessionId"/> key (version, createdAt, cwd, composition, profile, preset, seedLength).
/// </summary>
public sealed class ProjectionCacheIdentity
{
    /// <summary>Creates an identity from header fields.</summary>
    public ProjectionCacheIdentity(
        int version,
        long createdAt,
        string? cwd = null,
        string? composition = null,
        string? profile = null,
        string? preset = null,
        SessionLogOffset? inheritedEventCount = null,
        SessionSubagentOrigin? subagentOrigin = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(createdAt);
        if (inheritedEventCount is { } inherited)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(inherited.Value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(inherited.Value, 9_007_199_254_740_991);
        }

        Version = version;
        CreatedAt = createdAt;
        Cwd = cwd;
        Composition = composition;
        Profile = profile;
        Preset = preset;
        InheritedEventCount = inheritedEventCount;
        SubagentOrigin = subagentOrigin;
    }

    /// <summary>Creates an identity from a session header.</summary>
    public ProjectionCacheIdentity(SessionHeader header)
        : this(
            header.Version,
            header.CreatedAt,
            header.Cwd,
            header.Composition,
            header.Profile,
            header.Preset,
            header.InheritedEventCount,
            header.SubagentOrigin)
    {
    }

    /// <summary>Gets the session event-format version.</summary>
    public int Version { get; }

    /// <summary>Gets the header creation timestamp.</summary>
    public long CreatedAt { get; }

    /// <summary>Gets the header cwd, when present.</summary>
    public string? Cwd { get; }

    /// <summary>Gets the composition identity, when present.</summary>
    public string? Composition { get; }

    /// <summary>Gets the profile identity, when present.</summary>
    public string? Profile { get; }

    /// <summary>Gets the initial preset identity, when present.</summary>
    public string? Preset { get; }

    /// <summary>Gets the inherited event-prefix boundary, when present.</summary>
    public SessionLogOffset? InheritedEventCount { get; }

    /// <summary>缓存绑定的 exact durable 子代理来源。</summary>
    public SessionSubagentOrigin? SubagentOrigin { get; }

    /// <summary>Whether this identity names the same lifecycle as <paramref name="other"/>.</summary>
    public bool Matches(ProjectionCacheIdentity other)
        => other is not null
            && Version == other.Version
            && CreatedAt == other.CreatedAt
            && Cwd == other.Cwd
            && Composition == other.Composition
            && Profile == other.Profile
            && Preset == other.Preset
            && InheritedEventCount == other.InheritedEventCount
            && SubagentOrigin == other.SubagentOrigin;

    /// <summary>Whether this identity names the same lifecycle as <paramref name="header"/>.</summary>
    public bool Matches(SessionHeader header)
        => header is not null && Matches(new ProjectionCacheIdentity(header));

    /// <summary>
    /// 列表面 lifecycle 匹配（上游 <c>currentLifecycleMatches</c>）：format version、
    /// createdAt、cwd 与 seeded 判定一致即同一生命周期。checkpoint 先于 log flush，
    /// 行 seq 滞后是常态，列出读不再核 composition/profile/preset/origin 或行水位。
    /// </summary>
    public bool MatchesLifecycle(SessionHeader header)
        => header is not null
            && Version == header.Version
            && CreatedAt == header.CreatedAt
            && Cwd == header.Cwd
            && (InheritedEventCount is not null) == (header.InheritedEventCount is not null);

    /// <summary>
    /// 前代格式匹配（上游 <c>predecessorIdentityMatches</c>）：存储的 format version
    /// 低于 header 且 lifecycle 字段一致——旧版本写下的记录只贡献标题等保守视图。
    /// </summary>
    public bool MatchesPredecessor(SessionHeader header)
        => header is not null
            && Version < header.Version
            && CreatedAt == header.CreatedAt
            && Cwd == header.Cwd
            && (InheritedEventCount is not null) == (header.InheritedEventCount is not null);
}

/// <summary>One session's stored cache record.</summary>
public sealed class ProjectionCacheRecord
{
    /// <summary>Creates a cache record.</summary>
    public ProjectionCacheRecord(
        ProjectionCacheIdentity identity,
        IReadOnlyDictionary<string, ProjectionCheckpointRow> rows)
    {
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
        Rows = rows ?? throw new ArgumentNullException(nameof(rows));
    }

    /// <summary>Gets the bound log identity.</summary>
    public ProjectionCacheIdentity Identity { get; }

    /// <summary>Gets checkpoint rows keyed by projection key.</summary>
    public IReadOnlyDictionary<string, ProjectionCheckpointRow> Rows { get; }
}

/// <summary>Cold restore result: client snapshot plus refreshed checkpoint rows.</summary>
public sealed class ProjectionRestore
{
    /// <summary>Creates a restore result.</summary>
    public ProjectionRestore(
        ProjectionSnapshot snapshot,
        IReadOnlyDictionary<string, ProjectionCheckpointRow> checkpoint)
    {
        Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        Checkpoint = checkpoint ?? throw new ArgumentNullException(nameof(checkpoint));
    }

    /// <summary>Gets the snapshot at the supplied log end.</summary>
    public ProjectionSnapshot Snapshot { get; }

    /// <summary>Gets refreshed rows ready for write-back.</summary>
    public IReadOnlyDictionary<string, ProjectionCheckpointRow> Checkpoint { get; }
}
