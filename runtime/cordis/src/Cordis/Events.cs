namespace Cordis;

/// <summary>
/// The Cordis event bus. One bus is shared by the whole context tree; scoping
/// happens at the <see cref="Context"/> level (subscriptions made through a
/// context are removed when that context's scope is disposed).
/// <para>
/// Emission modes mirror cordis:
/// <list type="bullet">
/// <item><see cref="EmitAsync"/> — sequential, in registration order, return values ignored.</item>
/// <item><see cref="ParallelAsync"/> — all listeners started, then awaited together.</item>
/// <item><see cref="SerialAsync"/> — sequential; stops at and returns the first bailed result
/// (any value other than <c>null</c> and <c>false</c>).</item>
/// <item><see cref="BailAsync"/> — sequential; stops at and returns the first bailed result.
/// A listener returning <c>false</c> means "not handled" and the dispatch continues.</item>
/// <item><see cref="WaterfallAsync{TResult}"/> — listeners wrap a terminal delegate and
/// must call the supplied <c>next</c> continuation to enter the rest of the chain.</item>
/// </list>
/// Ordinary dispatch propagates listener exceptions to its caller. Only the explicit
/// <see cref="EmitContained"/> notification entry point routes failures to
/// <see cref="LifecycleEvents.Error"/>.
/// 强类型订阅拒绝非 null 的不兼容参数，并报告事件名、从零开始的参数索引与类型。
/// 缺参及显式 null 保留 default 语义，包括不可空值类型的默认值。
/// </para>
/// </summary>
public sealed class EventService
{
    private sealed class Hook
    {
        public required string Name { get; init; }
        public required Func<object?[], ValueTask<object?>> Callback { get; init; }
        public required object Original { get; init; }
        public bool Once { get; init; }

        // F001：并发 dispatch 可能都已把同一 once hook 纳入各自 snapshot，
        // 仅靠从事件桶摘除无法阻止重复调用；以原子认领保证至多一次。
        // 偏离上游：cordis 的 once 是「dispose() 后调用」，重叠的异步 dispatch 同样
        // 可能各调一次；Longe 的 dispatch 可跨线程并发，故收紧为严格 at-most-once。
        // 注销与 once 的认领共用一个状态字，只有先完成认领的派发可执行。
        private int _retired;
        public bool IsLive => Volatile.Read(ref _retired) == 0;
        public void Retire() => Interlocked.Exchange(ref _retired, 1);

        public Context? Owner { get; init; }

        /// <summary>
        /// 原子认领 once hook：只有赢得认领的 dispatch 调用 callback，输掉的
        /// dispatch 须按「该 listener 不存在」处理。
        /// </summary>
        public bool TryClaimOnce() => Interlocked.CompareExchange(ref _retired, 1, 0) == 0;
        public Func<Context?, Context?, bool>? Visibility { get; init; }
    }

    private sealed class Subscription : IDisposable
    {
        private EventService? _owner;
        private readonly Hook _hook;

        public Subscription(EventService owner, Hook hook)
        {
            _owner = owner;
            _hook = hook;
        }

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Remove(_hook);
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, List<Hook>> _hooksByName = new(StringComparer.Ordinal);
    private IEventTracer? _tracer;

    internal EventService()
    {
    }

    /// <summary>
    /// Opt-in 派发 tracer（#196）：默认 <see langword="null"/>（零额外分配）。
    /// tracer 故障被吞掉，不改变派发的返回值或异常语义。
    /// </summary>
    public IEventTracer? Tracer
    {
        get => Volatile.Read(ref _tracer);
        set => Volatile.Write(ref _tracer, value);
    }

    /// <summary>
    /// 当前全部监听器的只读投影（#196）：事件名、owner fiber、scope 归属与过滤信息。
    /// 读取在注册锁内完成，返回的是脱离总线的快照；按事件名 ordinal 排序，
    /// 同名内保持实际派发顺序（包括 prepend）。
    /// </summary>
    public IReadOnlyList<EventListenerSnapshot> SnapshotListeners()
    {
        lock (_gate)
        {
            return _hooksByName.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .SelectMany(pair => pair.Value).Select(hook => new EventListenerSnapshot(
                hook.Name,
                hook.Owner?.Scope.FiberId,
                hook.Owner is not null,
                hook.Visibility is not null)).ToArray();
        }
    }

    /// <summary>Whether any listener is registered for <paramref name="name"/>.</summary>
    public bool HasListeners(string name)
    {
        lock (_gate)
        {
            return _hooksByName.ContainsKey(name);
        }
    }

    // ---- registration ----

    /// <summary>Registers a raw listener receiving the argument array. Returns an idempotent subscription.</summary>
    internal IDisposable On(string name, Func<object?[], ValueTask<object?>> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, listener, listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers a one-shot raw listener, removed before its first invocation.</summary>
    internal IDisposable Once(string name, Func<object?[], ValueTask<object?>> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, listener, listener, once: true, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers a synchronous listener with no arguments.</summary>
    internal IDisposable On(string name, Action listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, _ => { listener(); return ValueTasks.Null; }, listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers an asynchronous listener with no arguments.</summary>
    internal IDisposable On(string name, Func<ValueTask> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, async _ => { await listener(); return null; }, listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers a synchronous listener receiving one argument.</summary>
    internal IDisposable On<T1>(string name, Action<T1> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, args => { listener(Cast<T1>(name, args, 0)); return ValueTasks.Null; }, listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers an asynchronous listener receiving one argument.</summary>
    internal IDisposable On<T1>(string name, Func<T1, ValueTask> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, async args => { await listener(Cast<T1>(name, args, 0)); return null; }, listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers a synchronous listener receiving two arguments.</summary>
    internal IDisposable On<T1, T2>(string name, Action<T1, T2> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, args => { listener(Cast<T1>(name, args, 0), Cast<T2>(name, args, 1)); return ValueTasks.Null; }, listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers an asynchronous listener receiving two arguments.</summary>
    internal IDisposable On<T1, T2>(string name, Func<T1, T2, ValueTask> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, async args => { await listener(Cast<T1>(name, args, 0), Cast<T2>(name, args, 1)); return null; }, listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers a synchronous listener receiving three arguments.</summary>
    internal IDisposable On<T1, T2, T3>(string name, Action<T1, T2, T3> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, args => { listener(Cast<T1>(name, args, 0), Cast<T2>(name, args, 1), Cast<T3>(name, args, 2)); return ValueTasks.Null; }, listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers an asynchronous listener receiving three arguments.</summary>
    internal IDisposable On<T1, T2, T3>(string name, Func<T1, T2, T3, ValueTask> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, async args => { await listener(Cast<T1>(name, args, 0), Cast<T2>(name, args, 1), Cast<T3>(name, args, 2)); return null; }, listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers a result-producing listener (for serial/bail/waterfall).</summary>
    internal IDisposable On<TResult>(string name, Func<ValueTask<TResult>> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, async _ => await listener(), listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers a result-producing listener taking one argument.</summary>
    internal IDisposable On<T1, TResult>(string name, Func<T1, ValueTask<TResult>> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, async args => await listener(Cast<T1>(name, args, 0)), listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers a result-producing listener taking one argument (synchronous).</summary>
    internal IDisposable On<T1, TResult>(string name, Func<T1, TResult> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, args => new ValueTask<object?>(listener(Cast<T1>(name, args, 0))), listener, once: false, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers an around-waterfall listener with no event arguments.</summary>
    /// <param name="name">The event name.</param>
    /// <param name="listener">The listener, which must call its continuation to run the rest of the chain.</param>
    /// <param name="prepend">Whether to insert the listener before existing listeners.</param>
    /// <returns>An idempotent subscription that removes the listener.</returns>
    internal IDisposable OnWaterfall<TResult>(
        string name,
        Func<Func<ValueTask<TResult>>, ValueTask<TResult>> listener,
        bool prepend = false,
        DispatchFilter? filter = null,
        Context? owner = null)
        => Add(
            name,
            args => BoxAsync(listener(GetNext<TResult>(args, 0))),
            listener,
            once: false,
            prepend,
            owner: owner,
            visibility: filter?.Predicate);

    /// <summary>Registers an around-waterfall listener receiving one event argument.</summary>
    /// <param name="name">The event name.</param>
    /// <param name="listener">The listener, which must call its continuation to run the rest of the chain.</param>
    /// <param name="prepend">Whether to insert the listener before existing listeners.</param>
    /// <returns>An idempotent subscription that removes the listener.</returns>
    internal IDisposable OnWaterfall<T1, TResult>(
        string name,
        Func<T1, Func<ValueTask<TResult>>, ValueTask<TResult>> listener,
        bool prepend = false,
        DispatchFilter? filter = null,
        Context? owner = null)
        => Add(
            name,
            args => BoxAsync(listener(Cast<T1>(name, args, 0), GetNext<TResult>(args, 1))),
            listener,
            once: false,
            prepend,
            owner: owner,
            visibility: filter?.Predicate);

    /// <summary>Registers an around-waterfall listener receiving two event arguments.</summary>
    /// <param name="name">The event name.</param>
    /// <param name="listener">The listener, which must call its continuation to run the rest of the chain.</param>
    /// <param name="prepend">Whether to insert the listener before existing listeners.</param>
    /// <returns>An idempotent subscription that removes the listener.</returns>
    internal IDisposable OnWaterfall<T1, T2, TResult>(
        string name,
        Func<T1, T2, Func<ValueTask<TResult>>, ValueTask<TResult>> listener,
        bool prepend = false,
        DispatchFilter? filter = null,
        Context? owner = null)
        => Add(
            name,
            args => BoxAsync(listener(
                Cast<T1>(name, args, 0),
                Cast<T2>(name, args, 1),
                GetNext<TResult>(args, 2))),
            listener,
            once: false,
            prepend,
            owner: owner,
            visibility: filter?.Predicate);

    /// <summary>Registers a one-shot synchronous listener with no arguments.</summary>
    internal IDisposable Once(string name, Action listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, _ => { listener(); return ValueTasks.Null; }, listener, once: true, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers a one-shot synchronous listener receiving one argument.</summary>
    internal IDisposable Once<T1>(string name, Action<T1> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, args => { listener(Cast<T1>(name, args, 0)); return ValueTasks.Null; }, listener, once: true, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers a one-shot asynchronous listener with no arguments.</summary>
    internal IDisposable Once(string name, Func<ValueTask> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, async _ => { await listener(); return null; }, listener, once: true, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>Registers a one-shot asynchronous listener receiving one argument.</summary>
    internal IDisposable Once<T1>(string name, Func<T1, ValueTask> listener, bool prepend = false, DispatchFilter? filter = null, Context? owner = null)
        => Add(name, async args => { await listener(Cast<T1>(name, args, 0)); return null; }, listener, once: true, prepend, owner: owner, visibility: filter?.Predicate);

    /// <summary>
    /// 按精确 delegate 引用移除 <paramref name="owner"/> 作用域子树注册的监听器（#1077）。
    /// </summary>
    /// <remarks>
    /// 只匹配 owner 归属落在 <paramref name="owner"/> 的 exact scope 或其后代 scope 上的 hook；
    /// 其他插件 scope 的注册、以及经 <c>EventService</c> 内部入口注册的无主 hook 一律不受影响，
    /// 保持「注册即回收」的所有权边界。公开入口是 <see cref="Context.Off(string, Delegate)"/>；
    /// 上游 dsh 只经 effect disposer 注销，没有按 delegate 的公共注销口。
    /// </remarks>
    /// <returns>被移除的监听器数量。</returns>
    internal int Off(string name, Delegate listener, Context owner)
    {
        ArgumentNullException.ThrowIfNull(listener);
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate)
        {
            if (!_hooksByName.TryGetValue(name, out var hooks))
            {
                return 0;
            }

            var removed = hooks.RemoveAll(h =>
            {
                if (!ReferenceEquals(h.Original, listener)
                    || h.Owner is not { } hookOwner
                    || !IsWithinScope(hookOwner.Scope, owner.Scope)) return false;
                h.Retire();
                return true;
            });
            if (hooks.Count == 0) _hooksByName.Remove(name);
            return removed;
        }
    }

    private static bool IsWithinScope(EffectScope scope, EffectScope ancestor)
    {
        for (var current = scope; current is not null; current = current.RuntimeParent)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private IDisposable Add(
        string name,
        Func<object?[], ValueTask<object?>> callback,
        object original,
        bool once,
        bool prepend,
        Context? owner = null,
        Func<Context?, Context?, bool>? visibility = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var hook = new Hook
        {
            Name = name,
            Callback = callback,
            Original = original,
            Once = once,
            Owner = owner,
            Visibility = visibility,
        };
        lock (_gate)
        {
            if (!_hooksByName.TryGetValue(name, out var hooks))
            {
                hooks = [];
                _hooksByName.Add(name, hooks);
            }

            if (!prepend)
            {
                hooks.Add(hook);
            }
            else
            {
                hooks.Insert(0, hook);
            }
        }

        return new Subscription(this, hook);
    }

    private void Remove(Hook hook)
    {
        lock (_gate)
        {
            hook.Retire();
            if (_hooksByName.TryGetValue(hook.Name, out var hooks))
            {
                hooks.Remove(hook);
                if (hooks.Count == 0) _hooksByName.Remove(hook.Name);
            }
        }
    }

    private List<Hook> Snapshot(string name, Context? target, Func<Context?, bool>? ownerGate = null)
    {
        Hook[] candidates;
        lock (_gate)
        {
            candidates = _hooksByName.TryGetValue(name, out var hooks) ? hooks.ToArray() : [];
        }

        // Visibility is decided before any listener runs. A filter that throws
        // fails the dispatch instead of silently hiding the listener; contained
        // dispatch routes that failure like a listener failure.
        return [.. candidates.Where(h =>
            (h.Visibility is null || h.Visibility(target, h.Owner))
            && (ownerGate is null || (h.Owner is not null && ownerGate(h.Owner))))];
    }

    // ---- emission ----

    /// <summary>
    /// Runs listeners sequentially in registration order; return values are ignored.
    /// A listener failure propagates immediately and prevents later listeners from running.
    /// </summary>
    public ValueTask EmitAsync(string name, params object?[] args)
        => EmitAsync(target: null, name, args);

    /// <summary>
    /// Runs listeners sequentially in registration order, with an explicit
    /// dispatch target visible to listener filters. Return values are ignored.
    /// </summary>
    /// <param name="target">The emitting context passed to visibility filters.</param>
    /// <param name="name">The event name.</param>
    /// <param name="args">Arguments passed to each listener.</param>
    public ValueTask EmitAsync(Context? target, string name, params object?[] args)
        => EmitCoreAsync(target, name, args, invocationScope: null);

    /// <summary>
    /// Starts listeners sequentially in registration order without waiting for asynchronous completion.
    /// Each listener failure is contained and routed to <see cref="LifecycleEvents.Error"/> when possible.
    /// </summary>
    /// <param name="name">The event name.</param>
    /// <param name="args">Arguments passed to each listener.</param>
    public void EmitContained(string name, params object?[] args)
        => EmitContained(target: null, name, args);

    /// <summary>
    /// Starts listeners sequentially without waiting, with an explicit
    /// dispatch target visible to listener filters.
    /// </summary>
    /// <param name="target">The emitting context passed to visibility filters.</param>
    /// <param name="name">The event name.</param>
    /// <param name="args">Arguments passed to each listener.</param>
    public void EmitContained(Context? target, string name, params object?[] args)
        => EmitContained(target, name, ownerGate: null, args);

    /// <summary>
    /// Emitter-side owner gate (cordis <c>ctx.emit(self, ...)</c> with a context
    /// filter): only listeners owned by contexts the gate accepts run; ownerless
    /// raw subscriptions never match. Used for instance-local events such as
    /// <c>loader/volatile-update</c>.
    /// </summary>
    internal void EmitContained(
        Context? target,
        string name,
        Func<Context?, bool>? ownerGate,
        params object?[] args)
    {
        List<Hook> hooks;
        try
        {
            hooks = Snapshot(name, target, ownerGate);
        }
        catch (Exception ex)
        {
            _ = ContainFailureAsync(name, ex);
            return;
        }

        for (var index = 0; index < hooks.Count; index++)
        {
            try
            {
                var invocation = InvokeTracedAsync(name, "contained", index, hooks[index], args);
                if (!invocation.IsCompletedSuccessfully)
                {
                    _ = ObserveContainedAsync(name, invocation);
                }
            }
            catch (Exception ex)
            {
                _ = ContainFailureAsync(name, ex);
            }
        }
    }

    internal ValueTask EmitWithInvocationScopeAsync(
        string name,
        Func<Func<ValueTask>, ValueTask> invocationScope,
        params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(invocationScope);
        return EmitCoreAsync(target: null, name, args, invocationScope);
    }

    private async ValueTask EmitCoreAsync(
        Context? target,
        string name,
        object?[] args,
        Func<Func<ValueTask>, ValueTask>? invocationScope)
    {
        var hooks = Snapshot(name, target);
        for (var index = 0; index < hooks.Count; index++)
        {
            var hook = hooks[index];
            async ValueTask InvokeHookAsync()
            {
                _ = await InvokeTracedAsync(name, "emit", index, hook, args);
            }

            if (invocationScope is null)
            {
                await InvokeHookAsync();
            }
            else
            {
                await invocationScope(InvokeHookAsync);
            }
        }
    }

    /// <summary>
    /// Starts all listeners, waits for every listener to settle, then throws an
    /// <see cref="AggregateException"/> containing every failure when any listener failed;
    /// its message names the event (Cordis 4.0.0-rc.12).
    /// </summary>
    public ValueTask ParallelAsync(string name, params object?[] args)
        => ParallelAsync(target: null, name, args);

    /// <summary>
    /// Starts all listeners concurrently with an explicit dispatch target
    /// visible to listener filters.
    /// </summary>
    /// <param name="target">The emitting context passed to visibility filters.</param>
    /// <param name="name">The event name.</param>
    /// <param name="args">Arguments passed to each listener.</param>
    public async ValueTask ParallelAsync(Context? target, string name, params object?[] args)
    {
        var parallelHooks = Snapshot(name, target);
        var tasks = parallelHooks.Select((h, index) => CaptureFailureAsync(h, args, name, index)).ToArray();
        var failures = (await Task.WhenAll(tasks)).OfType<Exception>().ToArray();
        if (failures.Length > 0)
        {
            throw new AggregateException($"one or more listeners of event \"{name}\" failed", failures);
        }
    }

    /// <summary>
    /// Runs listeners sequentially; stops at and returns the first bailed
    /// result (any value other than <c>null</c> and <c>false</c>).
    /// A listener failure propagates immediately and prevents later listeners from running.
    /// Dispatch semantics are identical to <see cref="BailAsync(string, object?[])"/>;
    /// the two entry points exist only to mirror cordis' vocabulary, and callers
    /// must not rely on any difference between them.
    /// </summary>
    public ValueTask<object?> SerialAsync(string name, params object?[] args)
        => SerialAsync(target: null, name, args);

    /// <summary>
    /// Runs listeners sequentially with an explicit dispatch target visible
    /// to listener filters.
    /// </summary>
    /// <param name="target">The emitting context passed to visibility filters.</param>
    /// <param name="name">The event name.</param>
    /// <param name="args">Arguments passed to each listener.</param>
    public async ValueTask<object?> SerialAsync(Context? target, string name, params object?[] args)
    {
        var serialHooks = Snapshot(name, target);
        for (var index = 0; index < serialHooks.Count; index++)
        {
            var result = await InvokeTracedAsync(name, "serial", index, serialHooks[index], args);
            if (IsBailed(result))
            {
                return result;
            }
        }

        return null;
    }

    /// <summary>
    /// Runs listeners sequentially; stops at and returns the first bailed
    /// result. A listener returning <c>false</c> means "not handled" and the
    /// dispatch continues.
    /// A listener failure propagates immediately and prevents later listeners from running.
    /// Dispatch semantics are identical to <see cref="SerialAsync"/>; only the
    /// typed <see cref="BailAsync{TResult}"/> overload adds behavior on top.
    /// </summary>
    public ValueTask<object?> BailAsync(string name, params object?[] args)
        => BailAsync(target: null, name, args);

    /// <summary>
    /// Runs listeners sequentially with an explicit dispatch target visible
    /// to listener filters.
    /// </summary>
    /// <param name="target">The emitting context passed to visibility filters.</param>
    /// <param name="name">The event name.</param>
    /// <param name="args">Arguments passed to each listener.</param>
    public async ValueTask<object?> BailAsync(Context? target, string name, params object?[] args)
    {
        var bailHooks = Snapshot(name, target);
        for (var index = 0; index < bailHooks.Count; index++)
        {
            var result = await InvokeTracedAsync(name, "bail", index, bailHooks[index], args);
            if (IsBailed(result))
            {
                return result;
            }
        }

        return null;
    }

    /// <summary>Typed <see cref="BailAsync"/>: returns the first non-<c>null</c> result cast to <typeparamref name="TResult"/>.</summary>
    public ValueTask<TResult?> BailAsync<TResult>(string name, params object?[] args)
        where TResult : class
        => BailAsync<TResult>(target: null, name, args);

    /// <summary>
    /// Typed bail dispatch with an explicit dispatch target visible to
    /// listener filters.
    /// </summary>
    /// <param name="target">The emitting context passed to visibility filters.</param>
    /// <param name="name">The event name.</param>
    /// <param name="args">Arguments passed to each listener.</param>
    public async ValueTask<TResult?> BailAsync<TResult>(Context? target, string name, params object?[] args)
        where TResult : class
        => (TResult?)await BailAsync(target, name, args).ConfigureAwait(false);

    /// <summary>
    /// Composes listeners around <paramref name="terminal"/>. Each listener
    /// receives the original event arguments and a continuation; omitting the
    /// continuation short-circuits every remaining listener and the terminal.
    /// Downstream exceptions propagate through outer listeners and then to the
    /// caller when no listener handles them.
    /// </summary>
    /// <remarks>
    /// 每次 listener 调用拿到的 <c>next</c> 都是<b>单次使用</b>的（#1077）：第二次调用
    /// 立即以 <see cref="InvalidOperationException"/> 失败（typed listener 中表现为
    /// faulted <see cref="ValueTask{TResult}"/>），不会再推进链条，因此 terminal 对一次派发
    /// 至多执行一次，后续 listener 也不会因重复 <c>next</c> 被跳过。有意偏离 dsh
    /// <c>687f282e</c> 的 <c>vendor/cordis</c> <c>waterfall</c>：上游 <c>next</c> 每次调用都
    /// <c>cbs.shift() ?? inner</c>，重复调用会跳过下一个 listener 或重跑 inner；Longe 的 terminal
    /// 承载有副作用的默认行为，且派发可跨线程并发，故收紧为显式失败而不是静默重放。
    /// </remarks>
    /// <param name="name">The event name.</param>
    /// <param name="terminal">The built-in behavior at the innermost point of the chain.</param>
    /// <param name="args">Arguments passed unchanged to every listener.</param>
    /// <returns>The outermost listener result, or the terminal result when no listener intercepts it.</returns>
    /// <exception cref="InvalidOperationException">A listener invoked its <c>next</c> continuation more than once.</exception>
    public ValueTask<TResult> WaterfallAsync<TResult>(
        string name,
        Func<ValueTask<TResult>> terminal,
        params object?[] args)
        => WaterfallAsync(target: null, name, terminal, args);

    /// <summary>
    /// Composes listeners around <paramref name="terminal"/> with an explicit
    /// dispatch target visible to listener filters.
    /// </summary>
    /// <remarks>
    /// <c>next</c> 单次使用语义同 <see cref="WaterfallAsync{TResult}(string, Func{ValueTask{TResult}}, object?[])"/>。
    /// </remarks>
    /// <param name="target">The emitting context passed to visibility filters.</param>
    /// <param name="name">The event name.</param>
    /// <param name="terminal">The built-in behavior at the innermost point of the chain.</param>
    /// <param name="args">Arguments passed unchanged to every listener.</param>
    /// <exception cref="InvalidOperationException">A listener invoked its <c>next</c> continuation more than once.</exception>
    public async ValueTask<TResult> WaterfallAsync<TResult>(
        Context? target,
        string name,
        Func<ValueTask<TResult>> terminal,
        params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(terminal);
        var hooks = Snapshot(name, target);

        // 位置 position 的 continuation 只能被认领一次：它代表「进入 position 及之后的链」。
        Func<ValueTask<object?>> CreateNext(int position)
        {
            var consumed = 0;
            return () => Interlocked.Exchange(ref consumed, 1) == 0
                ? InvokeFromAsync(position)
                : throw new InvalidOperationException(
                    $"Waterfall listener for '{name}' invoked its next continuation more than once.");
        }

        async ValueTask<object?> InvokeFromAsync(int position)
        {
            for (var index = position; index < hooks.Count; index++)
            {
                // 输掉认领的 once hook 视同不存在：直接进入后续 listener / terminal，
                // 而不是以 null 结果截断整条链。
                var hook = hooks[index];
                if (!TryClaim(hook))
                {
                    continue;
                }

                // 每个 listener 拿到自己的参数数组与 continuation，互不共享推进状态。
                var callbackArgs = new object?[args.Length + 1];
                args.CopyTo(callbackArgs, 0);
                callbackArgs[^1] = CreateNext(index + 1);
                return await InvokeTracedAsync(name, "waterfall", index, hook, callbackArgs, claimed: true);
            }

            return await terminal();
        }

        return CastResult<TResult>(await CreateNext(0)());
    }

    private async Task<Exception?> CaptureFailureAsync(Hook hook, object?[] args, string? name = null, int index = 0)
    {
        if (name is null)
        {
            try
            {
                _ = await InvokeRaw(hook, args);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        try
        {
            _ = await InvokeTracedAsync(name, "parallel", index, hook, args);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private async Task ObserveContainedAsync(string source, ValueTask<object?> invocation)
    {
        try
        {
            await invocation.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await ContainFailureAsync(source, ex).ConfigureAwait(false);
        }
    }

    private async Task ContainFailureAsync(string source, Exception error)
    {
        var hasErrorListener = source != LifecycleEvents.Error && HasListeners(LifecycleEvents.Error);
        if (hasErrorListener)
        {
            try
            {
                await EmitAsync(LifecycleEvents.Error, error, source).ConfigureAwait(false);
                return;
            }
            catch (Exception reportFailure)
            {
                LifecycleFallback.Write($"error listener reporting '{source}'", reportFailure);
            }
        }

        LifecycleFallback.Write($"contained listener '{source}'", error);
    }

    /// <summary>
    /// 已注销的候选不能再进入回调；once hook 还需原子认领，并随即摘除。
    /// </summary>
    private bool TryClaim(Hook hook)
    {
        if (!hook.Once)
        {
            return hook.IsLive;
        }

        if (!hook.TryClaimOnce())
        {
            return false;
        }

        Remove(hook);
        return true;
    }

    /// <summary>
    /// 调用 listener。输掉认领的 once hook 返回 <c>null</c>：对 emit / parallel
    /// 被忽略，对 serial / bail 不构成命中，与「该 listener 不存在」一致；
    /// waterfall 在 <see cref="WaterfallAsync{TResult}(Context?, string, Func{ValueTask{TResult}}, object?[])"/>
    /// 中预先认领并跳过，不经此路径返回 <c>null</c>。
    /// </summary>
    private ValueTask<object?> InvokeRaw(Hook hook, object?[] args, bool claimed = false)
    {
        if (!claimed && !TryClaim(hook))
        {
            return ValueTasks.Null;
        }

        return hook.Callback(args);
    }

    /// <summary>
    /// 带可选追踪的监听器调用：未启用 tracer 时与 <see cref="InvokeRaw"/> 完全同路
    /// （不分配 Stopwatch、不装箱）；启用后按调用记录耗时与失败消息，tracer 异常被吞。
    /// </summary>
    private ValueTask<object?> InvokeTracedAsync(string name, string mode, int index, Hook hook, object?[] args, bool claimed = false)
    {
        var tracer = Tracer;
        if (tracer is null)
        {
            return InvokeRaw(hook, args, claimed);
        }

        // 先认领再计时：输掉认领的 once hook 视同不存在，不产生 trace。
        if (!claimed && !TryClaim(hook))
        {
            return ValueTasks.Null;
        }

        return TraceCoreAsync(tracer, name, mode, index, hook, args);

        async ValueTask<object?> TraceCoreAsync(IEventTracer active, string @event, string dispatchMode, int listenerIndex, Hook traced, object?[] arguments)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                var result = await InvokeRaw(traced, arguments, claimed: true).ConfigureAwait(false);
                Report(active, @event, dispatchMode, listenerIndex, traced,
                    System.Diagnostics.Stopwatch.GetTimestamp() - start, fault: null);
                return result;
            }
            catch (Exception error)
            {
                Report(active, @event, dispatchMode, listenerIndex, traced,
                    System.Diagnostics.Stopwatch.GetTimestamp() - start, fault: error.Message);
                throw;
            }
        }
    }

    private static void Report(IEventTracer tracer, string @event, string mode, int index, Hook hook, long elapsed, string? fault)
    {
        try
        {
            tracer.OnDispatch(new EventDispatchTrace(
                @event,
                mode,
                index,
                hook.Owner?.Scope.FiberId,
                elapsed * 1_000_000 / System.Diagnostics.Stopwatch.Frequency,
                fault));
        }
        catch
        {
            // tracer 故障不得改变 dispatch 的返回值或异常语义。
        }
    }

    private static T Cast<T>(string name, object?[] args, int index)
    {
        // 缺参对应 JS undefined；显式 null 也保留既有 default 语义（包括值类型）。
        if (index >= args.Length || args[index] is null) return default!;
        if (args[index] is T value) return value;
        throw new InvalidCastException(
            $"Event '{name}' argument {index}: expected '{typeof(T).FullName}', actual '{args[index]!.GetType().FullName}'.");
    }

    private static Func<ValueTask<TResult>> GetNext<TResult>(object?[] args, int index)
    {
        if (args.Length <= index || args[index] is not Func<ValueTask<object?>> next)
        {
            throw new InvalidOperationException("An around-waterfall listener requires a next continuation.");
        }

        return async () => CastResult<TResult>(await next());
    }

    private static TResult CastResult<TResult>(object? result)
        => result is null ? default! : (TResult)result;

    private static async ValueTask<object?> BoxAsync<TResult>(ValueTask<TResult> result)
        => await result;

    /// <summary>
    /// Cordis' bail predicate: a listener result stops a serial/bail dispatch
    /// when it is neither <c>null</c> nor <c>false</c>.
    /// </summary>
    private static bool IsBailed(object? value) => value is not null and not false;

    private static class ValueTasks
    {
        public static readonly ValueTask<object?> Null = new(result: null);
    }
}
