using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>
/// Build-wide registry and validator for merge-extensible session event types.
/// </summary>
public sealed class SessionEventCatalog
{
    private sealed class ScopedRegistration : IDisposable
    {
        private SessionEventCatalog? _owner;
        private SessionEventType? _type;

        public ScopedRegistration(SessionEventCatalog owner, SessionEventType type)
        {
            _owner = owner;
            _type = type;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null)
            {
                return;
            }

            var type = Interlocked.Exchange(ref _type, null);
            if (type is not null)
            {
                owner.ReleaseScoped(type);
            }
        }
    }

    private sealed class PermanentRegistration : IDisposable
    {
        public static PermanentRegistration Instance { get; } = new();

        public void Dispose()
        {
        }
    }

    private sealed class ScopedProjection : IDisposable
    {
        private SessionEventCatalog? _owner;
        private SessionMessageProjection? _projection;

        public ScopedProjection(SessionEventCatalog owner, SessionMessageProjection projection)
        {
            _owner = owner;
            _projection = projection;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null)
            {
                return;
            }

            var projection = Interlocked.Exchange(ref _projection, null);
            if (projection is not null)
            {
                owner.ReleaseProjection(projection);
            }
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, SessionEventType> _types;
    private readonly HashSet<string> _permanentTypes;
    private readonly Dictionary<string, int> _scopedRefCounts;
    private readonly Dictionary<string, List<SessionEventType>> _scopedHolders;
    private readonly Dictionary<string, WeakReference<SessionEventType>> _retired;
    private readonly Dictionary<string, SessionMessageProjection> _projections;
    private readonly Dictionary<string, int> _projectionRefCounts;
    private readonly Dictionary<string, KnownSessionEvent> _knownVocabulary;
    private SessionEventType[] _allTypes;
    private long _generation;

    /// <summary>Creates a catalog containing core surface types and registered extensions.</summary>
    /// <param name="extensionTypes">Event descriptors known to this build.</param>
    /// <param name="knownVocabulary">发行版本固化的已知事件词汇条目。</param>
    public SessionEventCatalog(
        IEnumerable<SessionEventType>? extensionTypes = null,
        IEnumerable<KnownSessionEvent>? knownVocabulary = null)
    {
        _types = new Dictionary<string, SessionEventType>(StringComparer.Ordinal);
        _permanentTypes = new HashSet<string>(StringComparer.Ordinal);
        _scopedRefCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        _scopedHolders = new Dictionary<string, List<SessionEventType>>(StringComparer.Ordinal);
        _retired = new Dictionary<string, WeakReference<SessionEventType>>(StringComparer.Ordinal);
        _projections = new Dictionary<string, SessionMessageProjection>(StringComparer.Ordinal);
        _projectionRefCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        _knownVocabulary = new Dictionary<string, KnownSessionEvent>(StringComparer.Ordinal);

        foreach (var type in SessionEventTypes.All)
        {
            _knownVocabulary[type.Name] = new KnownSessionEvent(
                type.Name,
                type.RequiredOnRead,
                type.IsSurfaceEligible,
                type.DataType.Assembly.GetName().Name,
                DeclaringMember: null,
                DataTypeFullName: type.DataType.FullName,
                RequiresMessageProjection: type.RequiresMessageProjection);
        }

        if (knownVocabulary is not null)
        {
            FeedKnownVocabulary(knownVocabulary);
        }

        foreach (var type in SessionEventTypes.All.Concat(extensionTypes ?? []))
        {
            ValidatePermanent(type, nameof(extensionTypes));
            Add(type, nameof(extensionTypes));
            _permanentTypes.Add(type.Name);
        }

        _allTypes = _types.Values.ToArray();
    }

    /// <summary>向目录注入已知事件词汇，供可收集 ALC 注册 required-on-read 描述符时核对等价性。</summary>
    /// <param name="vocabulary">已知词汇条目序列。</param>
    public void FeedKnownVocabulary(IEnumerable<KnownSessionEvent> vocabulary)
    {
        ArgumentNullException.ThrowIfNull(vocabulary);
        lock (_gate)
        {
            foreach (var entry in vocabulary)
            {
                _knownVocabulary[entry.Name] = _knownVocabulary.TryGetValue(entry.Name, out var existing)
                    ? entry with
                    {
                        DataTypeFullName = entry.DataTypeFullName ?? existing.DataTypeFullName,
                        RequiresMessageProjection = entry.RequiresMessageProjection ?? existing.RequiresMessageProjection,
                        AssemblyName = entry.AssemblyName ?? existing.AssemblyName,
                        DeclaringMember = entry.DeclaringMember ?? existing.DeclaringMember,
                    }
                    : entry;
            }
        }
    }

    /// <summary>Gets the descriptors known to this build.</summary>
    public IReadOnlyCollection<SessionEventType> Types
    {
        get
        {
            lock (_gate)
            {
                return _allTypes;
            }
        }
    }

    /// <summary>
    /// Gets the monotonic registration generation. Any change to the foldable descriptor set or
    /// the registered message projections advances it, so an incrementally maintained surface
    /// knows its committed prefix must be re-folded under the new registrations.
    /// </summary>
    internal long Generation => Interlocked.Read(ref _generation);

    /// <summary>Adds one log-only extension type. Surface types remain the core set.</summary>
    public void Register(SessionEventType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        ValidatePermanent(type, nameof(type));
        lock (_gate)
        {
            Add(type, nameof(type));
            _permanentTypes.Add(type.Name);
            _allTypes = _types.Values.ToArray();
            AdvanceGenerationLocked();
        }
    }

    /// <summary>Adds <paramref name="type"/> when that name is not already registered.</summary>
    public bool TryRegister(SessionEventType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        ValidatePermanent(type, nameof(type));
        lock (_gate)
        {
            if (_types.TryGetValue(type.Name, out var registered))
            {
                if (registered.IsEquivalent(type))
                {
                    _permanentTypes.Add(type.Name);
                    return false;
                }

                throw new ArgumentException(
                    $"Duplicate session event type '{type.Name}' ({type.DataType.Assembly.GetName().Name} conflicts with registered type from {registered.DataType.Assembly.GetName().Name}).",
                    nameof(type));
            }

            Add(type, nameof(type));
            _permanentTypes.Add(type.Name);
            _allTypes = _types.Values.ToArray();
            AdvanceGenerationLocked();
            return true;
        }
    }

    /// <summary>
    /// Acquires a removable registration for one log-only extension descriptor.
    /// Identical registrations share the descriptor until the final lease is disposed.
    /// </summary>
    /// <param name="type">Event descriptor to register.</param>
    /// <returns>A lease that removes the descriptor when its final scoped registration ends.</returns>
    public IDisposable RegisterScoped(SessionEventType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        lock (_gate)
        {
            if (_types.TryGetValue(type.Name, out var registered))
            {
                if (!registered.IsEquivalent(type))
                {
                    throw new ArgumentException(
                        $"Duplicate session event type '{type.Name}' ({type.DataType.Assembly.GetName().Name} conflicts with registered type from {registered.DataType.Assembly.GetName().Name}).",
                        nameof(type));
                }

                if (_permanentTypes.Contains(type.Name))
                {
                    return PermanentRegistration.Instance;
                }

                _scopedRefCounts[type.Name]++;
                if (_scopedHolders.TryGetValue(type.Name, out var existingHolders))
                {
                    existingHolders.Add(type);
                }
                else
                {
                    _scopedHolders.Add(type.Name, [type]);
                }
                return new ScopedRegistration(this, type);
            }

            ValidateExtension(type, nameof(type));
            var collectibleAssembly = GetCollectibleAssembly(type.DataType);
            if (collectibleAssembly is not null)
            {
                if (_knownVocabulary.TryGetValue(type.Name, out var known))
                {
                    if (!known.IsEquivalent(type))
                    {
                        throw new ArgumentException(
                            $"Duplicate session event type '{type.Name}' ({type.DataType.Assembly.GetName().Name} conflicts with registered type from {known.AssemblyName ?? "known vocabulary"}).",
                            nameof(type));
                    }
                }
                else if (type.RequiredOnRead)
                {
                    throw new ArgumentException(
                        $"外部插件新增的事件请声明 requiredOnRead: false（事件 '{type.Name}' 来自可收集程序集 '{collectibleAssembly.GetName().Name}'）。",
                        nameof(type));
                }
            }

            _types.Add(type.Name, type);
            _scopedRefCounts.Add(type.Name, 1);
            _scopedHolders.Add(type.Name, [type]);
            _allTypes = _types.Values.ToArray();
            AdvanceGenerationLocked();
            return new ScopedRegistration(this, type);
        }
    }

    /// <summary>
    /// 获取针对某类消息投影事件的可回收租约（dsh <c>sessions.registerMessageProjection</c> 等价）。
    /// 目标类型必须声明 <see cref="SessionEventType.RequiresMessageProjection"/> 且与投影所持描述符结构等价；
    /// 同一或等价投影实现重复注册共享引用计数，最后一个租约释放后再次 fold 到该类型即失败关闭。
    /// 若同事件名但投影实现不同，则抛出包含冲突双方声明程序集的诊断异常。
    /// </summary>
    /// <param name="projection">The projection that interprets its declared event type.</param>
    /// <returns>A lease that removes the projection when its final scoped registration ends.</returns>
    public IDisposable RegisterMessageProjection(SessionMessageProjection projection)
    {
        ArgumentNullException.ThrowIfNull(projection);
        lock (_gate)
        {
            if (!_types.TryGetValue(projection.Type, out var descriptor))
            {
                throw new ArgumentException(
                    $"Message projection type '{projection.Type}' is not a registered session event type.",
                    nameof(projection));
            }

            if (!descriptor.IsEquivalent(projection.Descriptor))
            {
                throw new ArgumentException(
                    $"Message projection descriptor '{projection.Type}' ({projection.Descriptor.DataType.Assembly.GetName().Name}) conflicts with registered descriptor from {descriptor.DataType.Assembly.GetName().Name}.",
                    nameof(projection));
            }

            if (!descriptor.RequiresMessageProjection)
            {
                throw new ArgumentException(
                    $"Session event type '{projection.Type}' does not declare a message projection requirement.",
                    nameof(projection));
            }

            if (_projections.TryGetValue(projection.Type, out var registered))
            {
                if (!IsEquivalentProjection(registered, projection))
                {
                    throw new ArgumentException(
                        $"Duplicate message projection for session event type '{projection.Type}' ({projection.GetType().Assembly.GetName().Name} conflicts with registered projection from {registered.GetType().Assembly.GetName().Name}).",
                        nameof(projection));
                }

                _projectionRefCounts[projection.Type]++;
                return new ScopedProjection(this, projection);
            }

            _projections.Add(projection.Type, projection);
            _projectionRefCounts[projection.Type] = 1;
            AdvanceGenerationLocked();
            return new ScopedProjection(this, projection);
        }
    }

    private static bool IsEquivalentProjection(SessionMessageProjection a, SessionMessageProjection b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        return a.Descriptor.IsEquivalent(b.Descriptor)
            && string.Equals(a.GetType().FullName, b.GetType().FullName, StringComparison.Ordinal);
    }

    private void ReleaseProjection(SessionMessageProjection projection)
    {
        lock (_gate)
        {
            if (!_projections.TryGetValue(projection.Type, out var registered)
                || !IsEquivalentProjection(registered, projection)
                || !_projectionRefCounts.TryGetValue(projection.Type, out var refCount))
            {
                return;
            }

            if (refCount > 1)
            {
                _projectionRefCounts[projection.Type] = refCount - 1;
                return;
            }

            _projectionRefCounts.Remove(projection.Type);
            // 投影移除即失效：此后 fold 遇到该类型事件一律按"缺少投影"失败关闭，
            // 不复用任何已缓存的覆盖消息。代数推进让增量维护的 surface 在下一次
            // 读/写前按当前注册重折叠，而不是继续信任旧投影产出的覆盖。
            _projections.Remove(projection.Type);
            AdvanceGenerationLocked();
        }
    }

    private void Add(SessionEventType type, string paramName)
    {
        ArgumentNullException.ThrowIfNull(type);
        ValidateExtension(type, paramName);

        if (_types.TryGetValue(type.Name, out var registered))
        {
            if (registered.IsEquivalent(type))
            {
                return;
            }

            throw new ArgumentException(
                $"Duplicate session event type '{type.Name}' ({type.DataType.Assembly.GetName().Name} conflicts with registered type from {registered.DataType.Assembly.GetName().Name}).",
                paramName);
        }

        _types.Add(type.Name, type);
    }

    private static void ValidatePermanent(SessionEventType type, string paramName)
    {
        ArgumentNullException.ThrowIfNull(type);
        var collectibleAssembly = GetCollectibleAssembly(type.DataType);
        if (collectibleAssembly is not null)
        {
            throw new ArgumentException(
                $"来自可收集程序集的会话事件描述符不得进行永久注册（事件 '{type.Name}' 来自可收集程序集 '{collectibleAssembly.GetName().Name}'），外部插件事件请使用 RegisterScoped 进行作用域注册。",
                paramName);
        }
    }

    private static void ValidateExtension(SessionEventType type, string paramName)
    {
        if (type.IsSurfaceEligible && !SessionEventTypes.All.Any(t => t.IsEquivalent(type)))
        {
            throw new ArgumentException(
                $"Extension session event type '{type.Name}' cannot contribute to the fixed model-visible surface.",
                paramName);
        }
    }

    internal static Assembly? GetCollectibleAssembly(Type type)
    {
        if (type.Assembly.IsCollectible)
        {
            return type.Assembly;
        }

        if (type.HasElementType)
        {
            var elementAsm = GetCollectibleAssembly(type.GetElementType()!);
            if (elementAsm is not null)
            {
                return elementAsm;
            }
        }

        if (type.IsGenericType)
        {
            foreach (var arg in type.GetGenericArguments())
            {
                var argAsm = GetCollectibleAssembly(arg);
                if (argAsm is not null)
                {
                    return argAsm;
                }
            }
        }

        return null;
    }

    private void ReleaseScoped(SessionEventType type)
    {
        lock (_gate)
        {
            if (!_types.TryGetValue(type.Name, out var registered)
                || !registered.IsEquivalent(type)
                || !_scopedRefCounts.TryGetValue(type.Name, out var refCount))
            {
                return;
            }

            List<SessionEventType>? holders = null;
            if (_scopedHolders.TryGetValue(type.Name, out holders))
            {
                var idx = holders.FindIndex(h => ReferenceEquals(h, type));
                if (idx >= 0)
                {
                    holders.RemoveAt(idx);
                }
            }

            if (refCount > 1)
            {
                _scopedRefCounts[type.Name] = refCount - 1;
                if (ReferenceEquals(registered, type) && holders is { Count: > 0 })
                {
                    _types[type.Name] = holders[0];
                    _allTypes = _types.Values.ToArray();
                    AdvanceGenerationLocked();
                }
                return;
            }

            _scopedRefCounts.Remove(type.Name);
            _scopedHolders.Remove(type.Name);
            if (_permanentTypes.Contains(type.Name))
            {
                return;
            }

            _types.Remove(type.Name);
            // 已释放的 scoped 描述符以弱引用退役保留：既有 session 日志里已写入的
            // 该类型事件在 release 之后（例如宿主 teardown 期追加核心事件触发整段
            // ValidateLog）仍需按同一描述符折叠校验；弱引用不阻止可收集 ALC 卸载，
            // target 死亡即回落为 "unsupported by this build" 的 fail-closed 语义。
            // 同名再注册直接覆盖此条目；新事件 append 仍由 ValidateDescriptor 严格拒绝。
            // 增量维护的 surface 记录经退役描述符折叠过的类型名，target 死亡后下一次读写
            // 重折叠已提交日志，因而与逐次全量校验一样在该点失败关闭。
            _retired[type.Name] = new WeakReference<SessionEventType>(type);
            _allTypes = _types.Values.ToArray();
            AdvanceGenerationLocked();
        }
    }

    private void AdvanceGenerationLocked() => Interlocked.Increment(ref _generation);

    /// <summary>Verifies that a descriptor is registered or equivalent to the registered descriptor.</summary>
    /// <param name="descriptor">The descriptor to verify.</param>
    public void ValidateDescriptor(SessionEventType descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!TryGetType(descriptor.Name, out var registered))
        {
            throw new ArgumentException(
                $"Session event descriptor '{descriptor.Name}' is not registered in this catalog.",
                nameof(descriptor));
        }

        if (!registered.IsEquivalent(descriptor))
        {
            throw new ArgumentException(
                $"Session event descriptor '{descriptor.Name}' ({descriptor.DataType.Assembly.GetName().Name}) conflicts with registered descriptor from {registered.DataType.Assembly.GetName().Name}.",
                nameof(descriptor));
        }
    }

    /// <summary>Validates a complete log, including its ordered surface fold.</summary>
    /// <param name="events">A complete log or prefix beginning at sequence zero.</param>
    public void ValidateLog(IReadOnlyList<SessionEvent> events)
        => _ = FoldState(events);

    internal SurfaceFoldResult FoldSurface(IReadOnlyList<SessionEvent> events)
        => FoldState(events).ToResult();

    /// <summary>
    /// Folds a complete log from sequence zero through the same per-event transition an
    /// incremental append uses（dsh <c>foldSurface</c> 与 <c>SurfaceManager.validateNext</c>
    /// 共享 <c>planSurfaceEvent</c>）。
    /// </summary>
    internal SurfaceFoldState FoldState(IReadOnlyList<SessionEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        // 先取代数再折叠：折叠期间发生的注册变化让结果带旧代数，下一次读/写会再折叠一次。
        var state = new SurfaceFoldState(Generation);
        for (var index = 0; index < events.Count; index++)
        {
            var sessionEvent = events[index];
            state.Apply(sessionEvent, PlanSurfaceEvent(state, sessionEvent, events));
        }

        return state;
    }

    internal SurfaceFoldState FoldSparseState(
        IReadOnlyList<SessionEvent> events,
        long nextSeq,
        IReadOnlyCollection<string> requiredTypes)
    {
        ArgumentNullException.ThrowIfNull(events);
        var state = new SurfaceFoldState(Generation);
        foreach (var sessionEvent in events)
        {
            state.AdvanceTo(sessionEvent.Seq.Value);
            state.Apply(sessionEvent, PlanSurfaceEvent(
                state,
                sessionEvent,
                Array.Empty<SessionEvent>(),
                default,
                seq => state.Nodes.FirstOrDefault(item => item.Seq == seq)));
        }

        foreach (var requiredType in requiredTypes)
        {
            if (!IsFoldable(requiredType))
            {
                throw new NotSupportedException(
                    $"Session event type '{requiredType}' is required but unsupported by this build.");
            }

            state.ObserveRequiredType(requiredType);
        }

        state.AdvanceTo(nextSeq);
        return state;
    }

    internal bool RequiresSurfaceRetention(SessionEvent sessionEvent)
    {
        lock (_gate)
        {
            // 未知/可卸载描述符的载荷仍需在 HMR 注册变化后重新验证。
            return !TryGetFoldable(sessionEvent.Type, out var descriptor)
                || descriptor.IsSurfaceEligible
                || descriptor.RequiresMessageProjection
                || !_permanentTypes.Contains(sessionEvent.Type);
        }
    }

    /// <summary>
    /// Validates one event as the next position of <paramref name="state"/> and prepares its
    /// surface transition without mutating the state（dsh <c>planSurfaceEvent</c>）。
    /// </summary>
    /// <param name="state">The fold of every event before <paramref name="sessionEvent"/>.</param>
    /// <param name="sessionEvent">The candidate at <see cref="SurfaceFoldState.NextSeq"/>.</param>
    /// <param name="events">
    /// The contiguous log window handed to message projections; entries at or beyond the
    /// candidate sequence are not committed inputs.
    /// </param>
    internal SurfacePlan PlanSurfaceEvent(
        SurfaceFoldState state,
        SessionEvent sessionEvent,
        IReadOnlyList<SessionEvent> events,
        SessionLogOffset baseSeq = default,
        Func<SessionSeq, SessionEvent?>? currentNodeEvent = null)
    {
        ValidateEnvelope(sessionEvent, state.NextSeq);
        if (!TryGetFoldable(sessionEvent.Type, out var descriptor, out var retired))
        {
            if (!sessionEvent.Ignorable)
            {
                throw new NotSupportedException(
                    $"Session event type '{sessionEvent.Type}' is required but unsupported by this build.");
            }

            if (sessionEvent.SurfaceOp is not null || sessionEvent.SourceEventSeqs is not null)
            {
                throw new InvalidDataException(
                    "An unknown ignorable event cannot alter the model-visible surface.");
            }

            return SurfacePlan.None;
        }

        ValidatePayload(descriptor, sessionEvent);
        // 经退役弱引用折叠的类型记入 fold 状态：描述符被回收后，维护中的 surface
        // 在下一次读/写前重折叠并与逐次全量校验一样以 "unsupported" 失败关闭。
        var retiredType = retired ? sessionEvent.Type : null;
        SurfaceOp? operation = null;
        if (!descriptor.IsSurfaceEligible)
        {
            if (sessionEvent.SurfaceOp is not null || sessionEvent.SourceEventSeqs is not null)
            {
                throw new InvalidDataException(
                    $"Non-surface event '{sessionEvent.Type}' cannot carry surface metadata.");
            }
        }
        else
        {
            operation = sessionEvent.SurfaceOp
                ?? throw new InvalidDataException(
                    $"Surface event '{sessionEvent.Type}' requires a surface operation.");
            ValidateSources(sessionEvent);
        }

        // 消息投影派发（dsh planSurfaceEvent 同序）：先于 requires-projection
        // 判定与 surface append/replace；投影只看到此刻的节点与本 fold 已累积的
        // 覆盖消息，同一节点上的后续投影读得到先前投影的输出。
        SessionMessageProjection? projection;
        lock (_gate)
        {
            _projections.TryGetValue(sessionEvent.Type, out projection);
        }

        var nodes = state.Nodes;
        if (projection is not null)
        {
            var nodeSeqs = new SessionSeq[nodes.Count];
            var nodeSeqSet = new HashSet<SessionSeq>();
            for (var nodeIndex = 0; nodeIndex < nodes.Count; nodeIndex++)
            {
                nodeSeqs[nodeIndex] = nodes[nodeIndex].Seq;
                nodeSeqSet.Add(nodes[nodeIndex].Seq);
            }

            var context = new SessionMessageProjectionContext(
                Array.AsReadOnly(nodeSeqs),
                events,
                state.ProjectedView,
                baseSeq,
                currentNodeEvent ?? (seq => state.Nodes.FirstOrDefault(item => item.Seq == seq)));
            var overrides = new List<KeyValuePair<SessionSeq, ChatMessage>>();
            foreach (var entry in projection.Project(sessionEvent, context))
            {
                if (!nodeSeqSet.Contains(entry.Key))
                {
                    throw new InvalidDataException(
                        $"Projection event {sessionEvent.Seq} overrides seq {entry.Key.Value}, "
                        + "which is not a current surface node.");
                }

                ArgumentNullException.ThrowIfNull(entry.Value);
                overrides.Add(entry);
            }

            return SurfacePlan.Project(overrides).WithRetiredType(retiredType);
        }

        if (descriptor.RequiresMessageProjection)
        {
            throw new InvalidDataException(
                $"Session event '{sessionEvent.Type}' requires a message projection; "
                + "load its owning plugin or supply its projection definition.");
        }

        if (!descriptor.IsSurfaceEligible)
        {
            return SurfacePlan.None.WithRetiredType(retiredType);
        }

        if (operation!.Kind == SurfaceOpKind.Append)
        {
            return SurfacePlan.Append.WithRetiredType(retiredType);
        }

        var start = operation!.Start!.Value;
        var end = operation.End!.Value;
        var startIndex = nodes.FindIndex(item => item.Seq == start);
        var endIndex = nodes.FindIndex(item => item.Seq == end);
        if (startIndex < 0 || endIndex < 0 || startIndex > endIndex)
        {
            throw new InvalidDataException(
                $"Surface replace range {start}..{end} is not an ordered range on the current surface.");
        }

        var shadowed = nodes.GetRange(startIndex, endIndex - startIndex + 1);
        if (sessionEvent.SourceEventSeqs is null
            || shadowed.Select(item => item.Seq).Except(sessionEvent.SourceEventSeqs).Any())
        {
            throw new InvalidDataException(
                "A surface replacement must cite every shadowed surface node.");
        }

        // V3 protected head：surface node 0 上的 system/message 只能被恰好覆盖它自身的
        // system/message replace 改写；普通 replacement 与 compaction 不得消费它。
        if (startIndex == 0
            && nodes[0].Type == SessionEventTypes.SystemMessage.Name
            && (sessionEvent.Type != SessionEventTypes.SystemMessage.Name || shadowed.Count != 1))
        {
            throw new InvalidDataException(
                "Surface node 0 holds the system prompt and may be rewritten only by a "
                + "system/message over exactly that node.");
        }

        if (descriptor.IsEquivalent(SessionEventTypes.ToolResult))
        {
            if (shadowed is not [var original]
                || original.Type != SessionEventTypes.ToolResult.Name
                || !descriptor.AllowsReplacement(original.Data, sessionEvent.Data))
            {
                throw new InvalidDataException(
                    "A tool/result replacement may only change one current result's content.");
            }
        }

        return SurfacePlan.Replace(startIndex, endIndex).WithRetiredType(retiredType);
    }

    internal ChatMessage? ProjectMessage(SessionEvent sessionEvent)
        => ProjectMessage(sessionEvent, null);

    /// <summary>
    /// Derives one node's effective message: a projection override from the same
    /// fold wins over the descriptor's durable-payload projection（上游
    /// <c>context.messages.get(seq) ?? base</c> 同序）。覆盖消息以分离副本返回：
    /// 增量维护的 surface 跨调用复用同一覆盖实例，调用方改写列表或属性不得回流。
    /// </summary>
    internal ChatMessage? ProjectMessage(
        SessionEvent sessionEvent,
        IReadOnlyDictionary<SessionSeq, ChatMessage>? projectedMessages)
    {
        ArgumentNullException.ThrowIfNull(sessionEvent);
        if (projectedMessages is not null
            && projectedMessages.TryGetValue(sessionEvent.Seq, out var projected))
        {
            return Detach(projected);
        }

        return TryGetType(sessionEvent.Type, out var descriptor)
            ? descriptor.ProjectMessage(sessionEvent.Data)
            : null;
    }

    private static ChatMessage Detach(ChatMessage message)
    {
        // MEAI Clone 是浅复制：共享 Contents 列表与 AdditionalProperties 字典。
        var copy = message.Clone();
        copy.Contents = [.. message.Contents];
        copy.AdditionalProperties = message.AdditionalProperties is { } properties
            ? new AdditionalPropertiesDictionary(properties)
            : null;
        return copy;
    }

    private bool TryGetType(string name, out SessionEventType descriptor)
    {
        lock (_gate)
        {
            return _types.TryGetValue(name, out descriptor!);
        }
    }

    /// <summary>
    /// Resolves a descriptor for folding already-written events: active types plus
    /// retired scoped descriptors that are still alive. Never used for new appends —
    /// <see cref="ValidateDescriptor"/> stays restricted to active registrations.
    /// </summary>
    private bool TryGetFoldable(string name, out SessionEventType descriptor)
        => TryGetFoldable(name, out descriptor, out _);

    private bool TryGetFoldable(string name, out SessionEventType descriptor, out bool retired)
    {
        lock (_gate)
        {
            retired = false;
            if (_types.TryGetValue(name, out descriptor!))
            {
                return true;
            }

            if (_retired.TryGetValue(name, out var reference)
                && reference.TryGetTarget(out descriptor!))
            {
                retired = true;
                return true;
            }

            descriptor = null!;
            return false;
        }
    }

    /// <summary>
    /// Gets whether events named <paramref name="name"/> can still be folded: an active
    /// registration or a retired descriptor whose weak target is alive.
    /// </summary>
    internal bool IsFoldable(string name) => TryGetFoldable(name, out _);

    private static void ValidateEnvelope(SessionEvent sessionEvent, long expectedSequence)
    {
        ArgumentNullException.ThrowIfNull(sessionEvent);
        if (sessionEvent.Seq != new SessionSeq(expectedSequence))
        {
            throw new InvalidDataException(
                $"Session event seq {sessionEvent.Seq} is not contiguous; expected {expectedSequence}.");
        }

        if (!SessionJsonValue.IsSafeInteger(sessionEvent.Time))
        {
            throw new InvalidDataException(
                $"Session event time {sessionEvent.Time} is outside JSON's safe-integer range.");
        }

        try
        {
            SessionJsonValue.Validate(sessionEvent.Data);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"Session event '{sessionEvent.Type}' contains invalid JSON.",
                ex);
        }
    }

    private static void ValidatePayload(SessionEventType descriptor, SessionEvent sessionEvent)
    {
        try
        {
            descriptor.ValidateElement(sessionEvent.Data);
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException(
                $"Session event '{sessionEvent.Type}' has an invalid payload.",
                ex);
        }
    }

    private static void ValidateSources(SessionEvent sessionEvent)
    {
        if (sessionEvent.SourceEventSeqs is { Count: 0 }
            && sessionEvent.Type != SessionEventTypes.AssistantMessage.Name)
        {
            throw new InvalidDataException(
                "Only assistant/message may carry an empty sourceEventSeqs array.");
        }

        if (sessionEvent.SourceEventSeqs is null)
        {
            return;
        }

        var seen = new HashSet<SessionSeq>();
        foreach (var source in sessionEvent.SourceEventSeqs)
        {
            if (source >= sessionEvent.Seq
                || !seen.Add(source))
            {
                throw new InvalidDataException(
                    $"Invalid source event sequence {source} on event {sessionEvent.Seq}.");
            }
        }
    }
}
