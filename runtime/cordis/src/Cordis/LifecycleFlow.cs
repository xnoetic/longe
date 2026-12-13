namespace Cordis;

/// <summary>
/// 共享生命周期调用流分类：把 <see cref="EffectScope"/> cleanup、动态包自有 disposal
/// 与 <c>MountedComposition</c> 事务这三类重入判据收敛到同一套无锁栈模型。
/// </summary>
internal enum LifecycleFlowKind
{
    /// <summary><see cref="EffectScope"/> 的同步前缀与异步活动 cleanup callback。</summary>
    ScopeCleanup,

    /// <summary>外部包注册表发起的 exact handle disposal。</summary>
    PackageCleanup,

    /// <summary>组合加载器持事务锁执行的挂载/替换/处置窗口。</summary>
    CompositionLifecycle,
}

/// <summary>
/// 核心生命周期入口（<see cref="EffectScope.DisposeAsync"/>、<see cref="PluginHandle.DisposeAsync"/>、
/// <see cref="PluginHandle.RestartAsync"/>、<see cref="ServiceRegistration.DisposeAsync"/>）的重入判定结果。
/// </summary>
internal enum LifecycleCleanupJoin
{
    /// <summary>普通外部调用：直接发起并等待真实终态。</summary>
    External,

    /// <summary>cleanup callback 的同步前缀内自重入：只发起后台请求并立即返回，避免同步死锁。</summary>
    InlineSelf,

    /// <summary>跨 <c>await</c> 或继承 <see cref="ExecutionContext"/> 的异步自等待：上报告警并保留真实 join。</summary>
    YieldedSelf,
}

/// <summary>
/// Cordis 共享生命周期流原语（#1080）：统一管理两层 ambient 调用帧——
/// <list type="bullet">
/// <item><description><c>[ThreadStatic]</c> 同步内联栈：仅覆盖 callback 首个 <c>await</c> 让出前的同步前缀，不跨线程继承；</description></item>
/// <item><description><see cref="AsyncLocal{T}"/> 异步活动栈：跨 <c>await</c> 与继承 <see cref="ExecutionContext"/> 的子任务传播，
/// 并在帧退出时原子清空 owner/target 强引用，既让悬垂子任务立即看到帧失效，也不钉住可收集 ALC。</description></item>
/// </list>
/// </summary>
internal static class LifecycleFlow
{
    internal sealed class InlineScopeFrame(EffectScope scope, InlineScopeFrame? parent)
    {
        public EffectScope Scope { get; } = scope;

        public InlineScopeFrame? Parent { get; } = parent;
    }

    internal sealed class ActiveFrame
    {
        private readonly ActiveFrame? _origin;
        private object? _owner;
        private object? _target;

        public ActiveFrame(
            LifecycleFlowKind kind,
            object owner,
            object? target,
            ActiveFrame? parent)
        {
            Kind = kind;
            _owner = owner;
            _target = target;
            Parent = parent;
        }

        private ActiveFrame(ActiveFrame origin, ActiveFrame? parent)
        {
            Kind = origin.Kind;
            _origin = origin;
            Parent = parent;
        }

        public LifecycleFlowKind Kind { get; }

        public ActiveFrame? Parent { get; }

        public object? Owner => _origin is not null ? _origin.Owner : Volatile.Read(ref _owner);

        public object? Target => _origin is not null ? _origin.Target : Volatile.Read(ref _target);

        public bool IsActive => Owner is not null;

        public ActiveFrame Relink(ActiveFrame? parent)
            => new(_origin ?? this, parent);

        public void Deactivate()
        {
            if (_origin is not null)
            {
                _origin.Deactivate();
                return;
            }

            Interlocked.Exchange(ref _target, null);
            Interlocked.Exchange(ref _owner, null);
        }
    }

    private sealed class ActiveLease(ActiveFrame current, ActiveFrame? previous) : IDisposable
    {
        private ActiveFrame? _current = current;
        private ActiveFrame? _previous = previous;
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _current!.Deactivate();
                s_active.Value = _previous;
                _current = null;
                _previous = null;
            }
        }
    }

    /// <summary>
    /// <see cref="EffectScope"/> cleanup callback 的双阶段租约：同步前缀结束即退出内联栈，
    /// 整个异步 callback 结算后再撤销活动栈帧。
    /// </summary>
    internal sealed class ScopeCleanupLease : IDisposable
    {
        private readonly InlineScopeFrame? _previousInline;
        private readonly ActiveFrame? _previousActive;
        private ActiveFrame? _activeFrame;
        private int _inlineExited;
        private int _disposed;

        internal ScopeCleanupLease(
            InlineScopeFrame? previousInline,
            ActiveFrame activeFrame,
            ActiveFrame? previousActive)
        {
            _previousInline = previousInline;
            _activeFrame = activeFrame;
            _previousActive = previousActive;
        }

        public void ExitInline()
        {
            if (Interlocked.Exchange(ref _inlineExited, 1) == 0)
            {
                t_inlineScope = _previousInline;
            }
        }

        public void Dispose()
        {
            ExitInline();
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _activeFrame!.Deactivate();
                s_active.Value = _previousActive;
                _activeFrame = null;
            }
        }
    }

    [ThreadStatic]
    private static InlineScopeFrame? t_inlineScope;

    private static readonly AsyncLocal<ActiveFrame?> s_active = new();

    /// <summary>进入一次 <see cref="EffectScope"/> cleanup callback（同时压入同步内联帧与异步活动帧）。</summary>
    public static ScopeCleanupLease EnterScopeCleanup(EffectScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var previousActive = s_active.Value;
        var active = new ActiveFrame(LifecycleFlowKind.ScopeCleanup, scope, target: null, previousActive);
        s_active.Value = active;

        var previousInline = t_inlineScope;
        t_inlineScope = new InlineScopeFrame(scope, previousInline);
        return new ScopeCleanupLease(previousInline, active, previousActive);
    }

    /// <summary>进入一次异步生命周期流（如动态包自有 handle disposal 或组合事务）。</summary>
    public static IDisposable EnterActive(LifecycleFlowKind kind, object owner, object? target = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var previous = s_active.Value;
        var current = new ActiveFrame(kind, owner, target, previous);
        s_active.Value = current;
        return new ActiveLease(current, previous);
    }

    /// <summary>当前线程是否处于归属 <paramref name="owner"/> 子树（含因果 owner 链）的同步 cleanup 前缀内。</summary>
    public static bool IsInlineScopeCleanupWithin(EffectScope owner)
    {
        for (var frame = t_inlineScope; frame is not null; frame = frame.Parent)
        {
            if (EffectScope.IsWithin(frame.Scope, owner))
            {
                return true;
            }

            if (frame.Scope.CleanupCauses is not { } causes)
            {
                continue;
            }

            foreach (var causalOwner in causes.SnapshotOwners())
            {
                if (EffectScope.IsWithin(causalOwner, owner))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>当前线程是否处于由 <paramref name="registration"/> 触发的同步 cleanup 前缀内。</summary>
    public static bool IsInlineScopeCleanupCausedBy(ServiceRegistration registration)
    {
        for (var frame = t_inlineScope; frame is not null; frame = frame.Parent)
        {
            if (frame.Scope.CleanupCauses?.Contains(registration) == true)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>当前 ambient 调用流是否存在尚未结束的 <see cref="EffectScope"/> cleanup callback。</summary>
    public static bool HasActiveScopeCleanup
    {
        get
        {
            for (var frame = s_active.Value; frame is not null; frame = frame.Parent)
            {
                if (frame.Kind == LifecycleFlowKind.ScopeCleanup && frame.IsActive)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// 当前 ambient 调用流是否位于 <paramref name="owner"/> exact 子树的活动 cleanup callback 中
    /// （只认 exact 子树，不把其他插件的 service cleanup cause 当作本 scope）。
    /// </summary>
    public static bool IsActiveScopeCleanupWithin(EffectScope owner)
    {
        for (var frame = s_active.Value; frame is not null; frame = frame.Parent)
        {
            if (frame.Kind == LifecycleFlowKind.ScopeCleanup
                && frame.Owner is EffectScope scope
                && EffectScope.IsWithin(scope, owner))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>当前 ambient 调用流是否位于由 <paramref name="registration"/> 因果触发的活动 cleanup callback 中。</summary>
    public static bool IsActiveScopeCleanupCausedBy(ServiceRegistration registration)
    {
        for (var frame = s_active.Value; frame is not null; frame = frame.Parent)
        {
            if (frame.Kind == LifecycleFlowKind.ScopeCleanup
                && frame.Owner is EffectScope scope
                && scope.CleanupCauses?.Contains(registration) == true)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>判定 <see cref="EffectScope"/> 或 <see cref="PluginHandle"/> 入口的 cleanup 重入类别。</summary>
    public static LifecycleCleanupJoin ClassifyScopeCleanup(EffectScope? owner)
    {
        if (owner is null)
        {
            return LifecycleCleanupJoin.External;
        }

        if (IsInlineScopeCleanupWithin(owner))
        {
            return LifecycleCleanupJoin.InlineSelf;
        }

        return IsActiveScopeCleanupWithin(owner)
            ? LifecycleCleanupJoin.YieldedSelf
            : LifecycleCleanupJoin.External;
    }

    /// <summary>判定 <see cref="ServiceRegistration"/> 入口的因果与宿主 scope cleanup 重入类别。</summary>
    public static LifecycleCleanupJoin ClassifyServiceCleanup(
        EffectScope owner,
        ServiceRegistration registration)
    {
        if (IsInlineScopeCleanupCausedBy(registration))
        {
            return LifecycleCleanupJoin.InlineSelf;
        }

        if (!IsInlineScopeCleanupWithin(owner)
            && (IsActiveScopeCleanupWithin(owner) || IsActiveScopeCleanupCausedBy(registration)))
        {
            return LifecycleCleanupJoin.YieldedSelf;
        }

        return LifecycleCleanupJoin.External;
    }

    /// <summary>
    /// 当前 ambient 调用流是否存在指定 <paramref name="kind"/>、<paramref name="owner"/>
    /// （以及可选 <paramref name="target"/>）的活动帧。
    /// </summary>
    public static bool IsActive(LifecycleFlowKind kind, object owner, object? target = null)
    {
        for (var frame = s_active.Value; frame is not null; frame = frame.Parent)
        {
            if (frame.Kind == kind
                && ReferenceEquals(frame.Owner, owner)
                && (target is null || ReferenceEquals(frame.Target, target)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 剥离当前 ambient 中的全部 cleanup 帧（<see cref="LifecycleFlowKind.ScopeCleanup"/> 与
    /// <see cref="LifecycleFlowKind.PackageCleanup"/>）并在后台线程池启动 <paramref name="work"/>，
    /// 使派生的独立生命周期请求不继承 self-cleanup 特例；非 cleanup 的事务帧（如组合替换）保持原样且共享同一失效源。
    /// </summary>
    public static Task RunOutsideCleanup(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var previous = s_active.Value;
        s_active.Value = StripCleanupFrames(previous);
        try
        {
            return Task.Run(work);
        }
        finally
        {
            s_active.Value = previous;
        }
    }

    private static ActiveFrame? StripCleanupFrames(ActiveFrame? top)
    {
        List<ActiveFrame>? kept = null;
        for (var frame = top; frame is not null; frame = frame.Parent)
        {
            if (!IsCleanupKind(frame.Kind) && frame.IsActive)
            {
                (kept ??= []).Add(frame);
            }
        }

        if (kept is null)
        {
            return null;
        }

        ActiveFrame? rebuilt = null;
        for (var index = kept.Count - 1; index >= 0; index--)
        {
            rebuilt = kept[index].Relink(rebuilt);
        }

        return rebuilt;
    }

    private static bool IsCleanupKind(LifecycleFlowKind kind)
        => kind is LifecycleFlowKind.ScopeCleanup or LifecycleFlowKind.PackageCleanup;
}
