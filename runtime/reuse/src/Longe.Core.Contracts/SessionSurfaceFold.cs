using System.Collections.ObjectModel;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>Kind of one validated surface transition that has not mutated fold state yet.</summary>
internal enum SurfacePlanKind
{
    /// <summary>The event does not change the model-visible surface.</summary>
    None,

    /// <summary>The event appends one node to the surface tail.</summary>
    Append,

    /// <summary>The event replaces an ordered range of current nodes.</summary>
    Replace,

    /// <summary>The event rewrites current nodes' effective messages through a projection.</summary>
    Project,
}

/// <summary>One validated surface transition（dsh <c>SurfacePlan</c>）。</summary>
internal readonly struct SurfacePlan
{
    private SurfacePlan(
        SurfacePlanKind kind,
        int startIndex,
        int endIndex,
        IReadOnlyList<KeyValuePair<SessionSeq, ChatMessage>>? overrides,
        string? retiredType = null)
    {
        Kind = kind;
        StartIndex = startIndex;
        EndIndex = endIndex;
        Overrides = overrides;
        RetiredType = retiredType;
    }

    internal static SurfacePlan None => default;

    internal static SurfacePlan Append => new(SurfacePlanKind.Append, 0, 0, null);

    internal SurfacePlanKind Kind { get; }

    internal int StartIndex { get; }

    internal int EndIndex { get; }

    internal IReadOnlyList<KeyValuePair<SessionSeq, ChatMessage>>? Overrides { get; }

    /// <summary>Gets the event type name when it was folded through a retired weak descriptor.</summary>
    internal string? RetiredType { get; }

    internal SurfacePlan WithRetiredType(string? retiredType)
        => retiredType is null ? this : new(Kind, StartIndex, EndIndex, Overrides, retiredType);

    internal static SurfacePlan Replace(int startIndex, int endIndex)
        => new(SurfacePlanKind.Replace, startIndex, endIndex, null);

    internal static SurfacePlan Project(IReadOnlyList<KeyValuePair<SessionSeq, ChatMessage>> overrides)
        => new(SurfacePlanKind.Project, 0, 0, overrides);
}

/// <summary>
/// Mutable state shared by complete and incremental surface folds（dsh
/// <c>SurfaceFoldState</c>）：当前节点、投影覆盖、已折叠位置与三种单调代数。
/// </summary>
internal sealed class SurfaceFoldState
{
    private readonly Dictionary<SessionSeq, ChatMessage> _projected = [];
    private HashSet<string>? _retiredTypes;
    private HashSet<string>? _requiredTypes;

    internal SurfaceFoldState(long catalogGeneration)
    {
        CatalogGeneration = catalogGeneration;
        ProjectedView = new ReadOnlyDictionary<SessionSeq, ChatMessage>(_projected);
    }

    /// <summary>Gets the catalog registration generation this state was folded under.</summary>
    internal long CatalogGeneration { get; }

    /// <summary>Gets the current surface nodes in model-visible order.</summary>
    internal List<SessionEvent> Nodes { get; } = [];

    /// <summary>Gets a read-only view of the projection overrides accumulated so far.</summary>
    internal IReadOnlyDictionary<SessionSeq, ChatMessage> ProjectedView { get; }

    /// <summary>Gets the sequence the next folded event must carry.</summary>
    internal long NextSeq { get; private set; }

    /// <summary>Gets the count of committed surface transitions of any kind.</summary>
    internal long Revision { get; private set; }

    /// <summary>Gets the count of committed positional replacements.</summary>
    internal long ReplaceGeneration { get; private set; }

    /// <summary>Gets the count of committed replacements and message projections.</summary>
    internal long ContentGeneration { get; private set; }

    /// <summary>
    /// Gets whether any event type this state folded through a retired weak descriptor can no
    /// longer be resolved, so the committed log would now fail a complete fold.
    /// </summary>
    internal bool LostRetiredDescriptor(SessionEventCatalog catalog)
    {
        if (_retiredTypes is null)
        {
            return false;
        }

        foreach (var name in _retiredTypes)
        {
            if (!catalog.IsFoldable(name))
            {
                return true;
            }
        }

        return false;
    }

    internal bool LostRequiredDescriptor(SessionEventCatalog catalog)
    {
        if (_requiredTypes is null)
        {
            return false;
        }

        foreach (var name in _requiredTypes)
        {
            if (!catalog.IsFoldable(name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>复制一份独立的 fold 状态（批量追加的试算副本，dsh #7933）。</summary>
    internal SurfaceFoldState Clone()
    {
        var copy = new SurfaceFoldState(CatalogGeneration)
        {
            NextSeq = NextSeq,
            Revision = Revision,
            ReplaceGeneration = ReplaceGeneration,
            ContentGeneration = ContentGeneration,
        };
        copy.Nodes.AddRange(Nodes);
        foreach (var entry in _projected)
        {
            copy._projected[entry.Key] = entry.Value;
        }

        copy._retiredTypes = _retiredTypes is null ? null : new HashSet<string>(_retiredTypes, StringComparer.Ordinal);
        copy._requiredTypes = _requiredTypes is null ? null : new HashSet<string>(_requiredTypes, StringComparer.Ordinal);
        return copy;
    }

    internal void ObserveRequiredType(string type)
        => (_requiredTypes ??= new HashSet<string>(StringComparer.Ordinal)).Add(type);

    /// <summary>Commits one previously validated transition for the event at <see cref="NextSeq"/>.</summary>
    internal void Apply(SessionEvent sessionEvent, SurfacePlan plan)
    {
        if (!sessionEvent.Ignorable)
        {
            (_requiredTypes ??= new HashSet<string>(StringComparer.Ordinal)).Add(sessionEvent.Type);
        }

        if (plan.RetiredType is { } retiredType)
        {
            (_retiredTypes ??= new HashSet<string>(StringComparer.Ordinal)).Add(retiredType);
        }

        switch (plan.Kind)
        {
            case SurfacePlanKind.Append:
                Nodes.Add(sessionEvent);
                Revision++;
                break;
            case SurfacePlanKind.Replace:
                Nodes.RemoveRange(plan.StartIndex, plan.EndIndex - plan.StartIndex + 1);
                Nodes.Insert(plan.StartIndex, sessionEvent);
                Revision++;
                ReplaceGeneration++;
                ContentGeneration++;
                break;
            case SurfacePlanKind.Project:
                foreach (var entry in plan.Overrides!)
                {
                    _projected[entry.Key] = entry.Value;
                }

                Revision++;
                ContentGeneration++;
                break;
        }

        NextSeq = sessionEvent.Seq.Value + 1;
    }

    internal void AdvanceTo(long nextSeq)
    {
        if (nextSeq < NextSeq)
        {
            throw new InvalidOperationException("A surface fold cannot move backwards.");
        }

        NextSeq = nextSeq;
    }

    /// <summary>Reads the boundary and generations of the current fold without copying nodes.</summary>
    internal SurfaceGenerations Generations()
        => new(new SessionLogOffset(NextSeq), Revision, ReplaceGeneration, ContentGeneration);

    /// <summary>Gets whether a current surface node carries the event type <paramref name="type"/>.</summary>
    internal bool ContainsNodeType(string type)
    {
        foreach (var node in Nodes)
        {
            if (string.Equals(node.Type, type, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Detaches the current fold into an immutable cut.</summary>
    internal SurfaceFoldResult ToResult()
        => new(
            Array.AsReadOnly(Nodes.ToArray()),
            new ReadOnlyDictionary<SessionSeq, ChatMessage>(
                new Dictionary<SessionSeq, ChatMessage>(_projected)),
            new SessionLogOffset(NextSeq),
            Revision,
            ReplaceGeneration,
            ContentGeneration);
}

/// <summary>A validated candidate transition bound to the exact state that planned it.</summary>
internal readonly record struct SurfaceTransition(
    SurfaceFoldState State,
    SessionEvent Event,
    SurfacePlan Plan);

/// <summary>
/// Incremental owner of one log's surface acceptance and projection state（dsh
/// <c>SurfaceManager</c>）：追加只按维护中的 fold 状态校验新事件，代价与日志长度无关。
/// catalog 注册代数变化后，下一次计划或读取先按当前注册重折叠一次已提交前缀——
/// 与此前逐次全量校验在该点得出的结论一致（投影卸载即失败关闭，替换投影按新定义
/// 重新解释）。调用方负责串行化访问。
/// </summary>
internal sealed class SessionSurfaceTracker
{
    private readonly SessionEventCatalog _catalog;
    private readonly List<SessionEvent> _retainedEvents = [];
    private readonly HashSet<string> _requiredTypes = new(StringComparer.Ordinal);
    private SurfaceFoldState _state;

    /// <summary>Folds <paramref name="committed"/> from sequence zero into a maintained state.</summary>
    internal SessionSurfaceTracker(SessionEventCatalog catalog, IReadOnlyList<SessionEvent> committed)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _state = catalog.FoldState(committed);
        _retainedEvents.AddRange(committed.Where(catalog.RequiresSurfaceRetention));
        _requiredTypes.UnionWith(committed.Where(item => !item.Ignorable).Select(item => item.Type));
    }

    private SessionSurfaceTracker(
        SessionEventCatalog catalog,
        SurfaceFoldState state,
        IEnumerable<SessionEvent> retained,
        IEnumerable<string> requiredTypes)
    {
        _catalog = catalog;
        _state = state;
        _retainedEvents.AddRange(retained);
        _requiredTypes.UnionWith(requiredTypes);
    }

    /// <summary>
    /// 复制一份独立的试算 tracker（dsh #7933）：批量追加在副本上逐个接纳成员，全部成功才替换
    /// 维护中的 tracker，失败时原 tracker 保持不变。
    /// </summary>
    internal SessionSurfaceTracker Clone()
        => new(_catalog, _state.Clone(), _retainedEvents, _requiredTypes);

    /// <summary>Gets the exclusive boundary of the maintained fold.</summary>
    internal long NextSeq => _state.NextSeq;

    /// <summary>
    /// Validates <paramref name="candidate"/> as the next event after <paramref name="committed"/>
    /// without mutating the maintained state.
    /// </summary>
    internal SurfaceTransition Plan(
        SessionEvent candidate,
        IReadOnlyList<SessionEvent> events,
        SessionLogOffset baseSeq)
    {
        Refresh(candidate.Seq.Value);
        return new SurfaceTransition(
            _state,
            candidate,
            _catalog.PlanSurfaceEvent(_state, candidate, events, baseSeq, FindCurrentNode));
    }

    /// <summary>
    /// Commits a transition planned against the current state for the next position. Returns
    /// <see langword="false"/> without mutating anything when the maintained state was rebuilt
    /// after planning (a re-entrant read re-folded under changed registrations); the caller must
    /// plan the candidate again.
    /// </summary>
    internal bool TryCommit(SurfaceTransition transition)
    {
        if (!ReferenceEquals(transition.State, _state))
        {
            return false;
        }

        if (transition.Event.Seq.Value != _state.NextSeq)
        {
            throw new InvalidOperationException(
                "A surface transition can commit only at the position that planned it.");
        }

        _state.Apply(transition.Event, transition.Plan);
        if (!transition.Event.Ignorable)
        {
            _requiredTypes.Add(transition.Event.Type);
        }
        if (_catalog.RequiresSurfaceRetention(transition.Event))
        {
            _retainedEvents.Add(transition.Event);
        }
        return true;
    }

    /// <summary>Detaches the maintained fold of <paramref name="committed"/> into an immutable cut.</summary>
    internal SurfaceFoldResult Snapshot(long nextSeq)
    {
        Refresh(nextSeq);
        return _state.ToResult();
    }

    /// <summary>
    /// Reads the maintained fold's boundary and generations after the same refresh as
    /// <see cref="Snapshot"/>, without detaching nodes or projection overrides.
    /// </summary>
    internal SurfaceGenerations Generations(long nextSeq)
    {
        Refresh(nextSeq);
        return _state.Generations();
    }

    /// <summary>
    /// Gets whether the maintained fold, refreshed as for <see cref="Snapshot"/>, has a current node
    /// of event type <paramref name="type"/>.
    /// </summary>
    internal bool ContainsNodeType(long nextSeq, string type)
    {
        Refresh(nextSeq);
        return _state.ContainsNodeType(type);
    }

    private void Refresh(long nextSeq)
    {
        if (nextSeq != _state.NextSeq)
        {
            throw new InvalidOperationException(
                "The maintained session surface must cover exactly the committed log.");
        }

        if (_state.CatalogGeneration != _catalog.Generation
            || _state.LostRetiredDescriptor(_catalog)
            || _state.LostRequiredDescriptor(_catalog))
        {
            _state = _catalog.FoldSparseState(_retainedEvents, nextSeq, _requiredTypes);
        }
    }

    private SessionEvent? FindCurrentNode(SessionSeq seq)
        => _state.Nodes.FirstOrDefault(item => item.Seq == seq);
}
