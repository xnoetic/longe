namespace Cordis;

/// <summary>
/// A Cordis context — the union of three things:
/// <list type="bullet">
/// <item>a <see cref="Cordis.Registry"/> (service store, shared at the root),</item>
/// <item>an <see cref="Cordis.EventService"/> (event bus, shared at the root),</item>
/// <item>an <see cref="Cordis.EffectScope"/> (owned per fork — everything registered
/// through this context is reclaimed when the scope is disposed).</item>
/// </list>
/// Forked contexts share the root registry and event bus but own their scope,
/// which is what makes plugins independently unloadable.
/// </summary>
public class Context
{
    private sealed class OwnedEffect : IDisposable
    {
        private IDisposable? _resource;
        private IDisposable? _effect;
        private int _disposed;

        public void Publish(Func<IDisposable> publish)
        {
            var resource = publish()
                ?? throw new InvalidOperationException("an owned effect publisher returned null");
            if (Interlocked.CompareExchange(ref _resource, resource, null) is not null)
            {
                resource.Dispose();
                throw new InvalidOperationException("an owned effect was published more than once");
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Exchange(ref _resource, null)?.Dispose();
            }
        }

        public void AttachEffect(IDisposable effect)
        {
            if (Interlocked.CompareExchange(ref _effect, effect, null) is not null)
            {
                effect.Dispose();
                throw new InvalidOperationException("an owned effect backstop was attached more than once");
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Exchange(ref _effect, null)?.Dispose();
            }
        }

        public ValueTask DisposeFromScopeAsync()
        {
            DisposeResource();
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _effect, null)?.Dispose();
            DisposeResource();
        }

        private void DisposeResource()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Exchange(ref _resource, null)?.Dispose();
            }
        }
    }

    private readonly Context _runtimeRoot;
    private readonly StartupCoordinator? _startup;

    /// <summary>Creates a root context.</summary>
    public Context()
    {
        _runtimeRoot = this;
        _startup = new StartupCoordinator();
        Registry = new Registry(this);
        Events = new EventService();
        Scope = new EffectScope(this, parent: null);
        RegistrationBoundary = null;
        Scope.OnDispose(() => _startup.MarkDisposing(), "startup:mark-disposing");
    }

    private Context(
        Context root,
        EffectScope scope,
        ServicePublicationBatch? publicationBatch,
        ContextRegistrationBoundary? registrationBoundary,
        PluginHandle.Activation? activation)
    {
        Activation = activation;
        _runtimeRoot = root;
        Registry = root.Registry;
        Events = root.Events;
        Scope = scope;
        PublicationBatch = publicationBatch;
        RegistrationBoundary = registrationBoundary;
    }

    /// <summary>
    /// Gets the process root for an ordinary context. A bounded plugin context
    /// cannot expose that broader registration authority.
    /// </summary>
    public Context Root
    {
        get
        {
            RegistrationBoundary?.RejectRootAccess();
            return _runtimeRoot;
        }
    }

    internal Context RuntimeRoot => _runtimeRoot;

    /// <summary>Whether this is the root context.</summary>
    public bool IsRoot => ReferenceEquals(this, _runtimeRoot);

    /// <summary>The root-level service registry, shared by every fork.</summary>
    public Registry Registry { get; }

    /// <summary>The root-level event bus, shared by every fork.</summary>
    public EventService Events { get; }

    /// <summary>The effect scope owning everything registered through this context.</summary>
    public EffectScope Scope { get; }

    /// <summary>
    /// Gets the optional registration boundary inherited by this context
    /// subtree. Ordinary contexts have no boundary.
    /// </summary>
    internal ContextRegistrationBoundary? RegistrationBoundary { get; }

    internal ServicePublicationBatch? PublicationBatch { get; }

    internal PluginHandle.Activation? Activation { get; }

    /// <summary>
    /// The uid of the fiber that owns this context's activation (dsh
    /// <c>ctx.fiber</c> 的 ambient 身份），or null for the root context and
    /// non-fiber scopes. Forked children share the owning fiber's identity.
    /// </summary>
    public string? FiberId => Activation?.Scope?.FiberId;

    /// <summary>
    /// 拥有本 context 的 fiber 的 exact 激活代次：从 context 自身的 activation 权威
    /// （<c>DesiredState &gt;&gt; 1</c>，与 PluginHandle 同源）只读投影。该值按
    /// activation 冻结——fiber 重启后被替换的旧 context 仍报旧代，新 activation 的
    /// context 报新代；激活代次与连接/会话 epoch 是两条不同的代次轴，不得互替。
    /// 非 fiber 作用域为 null。
    /// </summary>
    public long? ActivationGeneration
        => Activation is { } activation ? activation.DesiredState >> 1 : null;

    /// <summary>
    /// Whether <see cref="StartAsync"/> has completed successfully on the root
    /// context. Observers needing the failure side of startup must await
    /// <see cref="StartAsync"/> or read <see cref="StartupPhase"/>.
    /// </summary>
    public bool IsReady => _runtimeRoot._startup!.IsReady;

    /// <summary>The root startup lifecycle phase.</summary>
    public ContextStartupPhase StartupPhase => _runtimeRoot._startup!.Phase;

    // ---- lifecycle ----

    /// <summary>
    /// Starts the application: emits <see cref="LifecycleEvents.Ready"/> and
    /// drains every <see cref="RunWhenReady"/> registration exactly once. The
    /// first call creates the single shared startup task; concurrent and later
    /// calls join it and observe the same outcome (fail-sticky on failure).
    /// Root-only.
    /// </summary>
    public ValueTask StartAsync()
    {
        if (!IsRoot)
        {
            throw new InvalidOperationException("Only the root context can be started.");
        }

        return _startup!.StartAsync(this);
    }

    /// <summary>
    /// Atomically registers startup work owned by this context's scope.
    /// Before and during startup the callback joins the single drain (a
    /// registration made while the root is starting can never miss the ready
    /// snapshot); after a successful startup it runs immediately and is
    /// awaited. Registration fails loud when startup already failed or the
    /// root is disposing, instead of queueing a callback that can never run.
    /// Work registered by a ready event listener runs as part of that listener
    /// and remains joined by the root outcome. Calling this method from a
    /// registered startup callback is rejected to prevent self-dependent waits.
    /// </summary>
    /// <param name="callback">The work to run once the root is ready.</param>
    /// <returns>A task completing when the callback has run.</returns>
    public ValueTask RunWhenReady(Func<ValueTask> callback)
        => _runtimeRoot._startup!.RunWhenReady(this, callback);

    internal ValueTask RunWhenReady(Func<ValueTask> callback, LifecycleCorrelation correlation)
        => _runtimeRoot._startup!.RunWhenReady(this, callback, correlation);

    /// <summary>Disposes this context's exact scope or the whole root context tree.</summary>
    public async ValueTask DisposeAsync()
    {
        // Startup phases belong to the root; forks dispose their own scope only.
        if (IsRoot)
        {
            _startup!.MarkDisposing();
            await Scope.DisposeAsync();
            _startup.MarkDisposed();
        }
        else
        {
            await Scope.DisposeAsync();
        }
    }

    // ---- services ----

    // A-33. A plain fork inherits its activation's declared dependencies. An unrelated
    // observation is live. Keep binding through the registration boundary on every read.
    private object? Lookup(Type key)
    {
        var view = Activation?.Injections;
        if (view is null || !view.Declares(key)) return Registry.Get(key);
        // A failed disposer can later retry, including across an await. A stale caller
        // outside that cleanup flow cannot use an already disposed context.
        if (Scope.State == EffectScopeState.Disposed && !LifecycleFlow.IsActiveScopeCleanupWithin(Scope))
            return null;
        return view.Read(key);
    }

    /// <summary>Reads the activation's injected instance or a live undeclared service.</summary>
    public T? Get<T>() where T : class
    {
        var service = Lookup(typeof(T));
        return service is null
            ? null
            : (T)(RegistrationBoundary?.BindService(this, typeof(T), service) ?? service);
    }

    /// <summary>Reads a service visible to this activation or throws if it is absent.</summary>
    public T Require<T>() where T : class
        => Get<T>() ?? throw new ServiceNotFoundException(typeof(T));

    /// <summary>Whether the service is visible to this activation.</summary>
    public bool Has<T>() => Lookup(typeof(T)) is not null;

    /// <summary>
    /// Provides a service owned by this context's scope. The returned
    /// registration reports initial activation through
    /// <see cref="ServiceRegistration.Completion"/> and can be disposed early;
    /// scope disposal remains the lifetime backstop. During plugin apply the
    /// service remains reserved until that apply succeeds, so the same apply
    /// must not await the registration's completion.
    /// </summary>
    /// <typeparam name="T">The service key.</typeparam>
    /// <param name="instance">The authoritative implementation.</param>
    /// <returns>The scope-bound registration.</returns>
    /// <exception cref="OperationCanceledException">当前 exact activation 尚未完成 apply 且所属 scope 已开始卸载，在 publisher 进入前拒绝注册。</exception>
    public ServiceRegistration Provide<T>(T instance) where T : class
        => Provide(typeof(T), instance);

    /// <summary>Provides <paramref name="instance"/> under <paramref name="key"/>.</summary>
    /// <param name="key">The service key.</param>
    /// <param name="instance">The authoritative implementation.</param>
    /// <returns>The scope-bound registration.</returns>
    /// <exception cref="OperationCanceledException">当前 exact activation 尚未完成 apply 且所属 scope 已开始卸载，在 publisher 进入前拒绝注册；普通已回收 context 仍抛出 <see cref="ObjectDisposedException"/>。</exception>
    public ServiceRegistration Provide(Type key, object instance)
    {
        RegistrationBoundary?.RejectServiceMutation();
        ServiceRegistration? registration = null;
        var startConvergence = static () => { };
        var publisherEntered = false;
        IDisposable scopeRegistration;
        var label = $"provide:{key.FullName}";
        try
        {
            scopeRegistration = Scope.RegisterEffect(
                () => registration!.DisposeAsync(),
                () =>
                {
                    publisherEntered = true;
                    registration = Registry.Provide(key, instance, Scope, PublicationBatch, out startConvergence);
                },
                () => registration?.InvalidateReservation(),
                label);
        }
        catch (ObjectDisposedException failure) when (!publisherEntered
            && failure.ObjectName == typeof(EffectScope).FullName
            && Scope.IsDisposed
            && Activation is { } activation
            && ReferenceEquals(activation.Scope, Scope)
            && !activation.ApplyFinished.Task.IsCompleted)
        {
            // unloading 先关闭注册，linked token 的取消回调可能尚未传播到此 scope。
            // 仅把尚未进入服务 publisher 的启动期 scope 拒绝归入取消；owner/权限/清理错误不在此边界。
            throw new OperationCanceledException("插件启动期间服务所属 scope 已开始卸载。", failure, Scope.Cancellation);
        }
        registration!.AttachToScope(scopeRegistration);
        startConvergence();
        return registration;
    }

    /// <summary>
    /// Updates a service provided by this exact scope and waits for dependent
    /// plugins to reach the requested generation.
    /// </summary>
    /// <typeparam name="T">The service key.</typeparam>
    /// <param name="instance">The replacement implementation.</param>
    public ValueTask SetAsync<T>(T instance) where T : class
        => SetAsync(typeof(T), instance);

    /// <summary>
    /// Updates <paramref name="key"/> when this exact scope owns its current
    /// registration and waits for dependent plugins to converge.
    /// </summary>
    /// <param name="key">The service key.</param>
    /// <param name="instance">The replacement implementation.</param>
    public ValueTask SetAsync(Type key, object instance)
    {
        RegistrationBoundary?.RejectServiceMutation();
        Func<ValueTask>? update = null;
        var activityFence = Scope.RegisterEffect(
            static () => ValueTask.CompletedTask,
            () => update = Registry.SetOwnedAsync(key, instance, Scope),
            label: $"service-update:{key.FullName}");
        activityFence.Dispose();
        return update!();
    }

    /// <summary>
    /// Removes a service provided by this exact scope and waits for dependent
    /// cleanup. Returns whether a registration was present.
    /// </summary>
    /// <typeparam name="T">The service key.</typeparam>
    public ValueTask<bool> RemoveAsync<T>() => RemoveAsync(typeof(T));

    /// <summary>
    /// Removes <paramref name="key"/> when this exact scope owns its current
    /// registration and waits for dependent cleanup.
    /// </summary>
    /// <param name="key">The service key.</param>
    /// <returns>Whether a registration was present.</returns>
    public ValueTask<bool> RemoveAsync(Type key)
    {
        RegistrationBoundary?.RejectServiceMutation();
        return Registry.RemoveOwnedAsync(key, Scope);
    }

    // ---- effects ----

    /// <summary>Registers a disposer on this context's scope. Alias of <see cref="Effect(Action)"/>.</summary>
    public void OnDispose(Action disposer, string? label = null) => Scope.OnDispose(disposer, label);

    /// <inheritdoc cref="OnDispose(Action)"/>
    public void OnDispose(Func<ValueTask> disposer, string? label = null) => Scope.OnDispose(disposer, label);

    /// <summary>
    /// Registers an effect: a disposer run when this context's scope is disposed.
    /// Every registration a plugin makes must be paired with an effect.
    /// </summary>
    public void Effect(Action disposer, string? label = null) => Scope.OnDispose(disposer, label);

    /// <inheritdoc cref="Effect(Action)"/>
    public void Effect(Func<ValueTask> disposer, string? label = null) => Scope.OnDispose(disposer, label);

    /// <summary>
    /// Publishes one synchronous disposable owned by this exact scope. The
    /// cleanup backstop is installed (under the hierarchy-active publication cut)
    /// before the publisher runs, and disposing the returned handle removes the
    /// resource early without leaving an unreachable scope callback.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 发布动作本身在 publication cut 之外执行（#1223 复审 #35）。调用方的发布代码经常是
    /// 「登记另一个 scope 的 effect」（服务侧的 <c>On</c>/<c>OnWaterfall</c>/<c>Register*</c> →
    /// 该服务自己 context 的 <c>RegisterEffect</c>），在 cut 内执行就会在持有本 scope 链锁时
    /// 再取另一条兄弟 scope 链锁——DEBUG 下报 <c>Cordis lock-order violation</c>，Release 下是
    /// 真实互等风险。
    /// </para>
    /// <para>
    /// 因此「发布时本 scope 与祖先都还活着」只在登记清理的那一刻是原子的：登记完成后到
    /// <paramref name="publish"/> 返回之前，本 scope 或祖先可能开始卸载（真并发），此时
    /// 发布仍会执行，但结果遵守下面的规则——<see cref="OwnedEffect"/> 在发布后复核
    /// <c>_disposed</c>，发现清理已开始就立即释放刚发布的资源。调用方不得假定
    /// <paramref name="publish"/> 不会在卸载开始后运行，也不得在发布里做不可撤销的外部副作用。
    /// </para>
    /// </remarks>
    /// <param name="publish">Synchronous factory executed after the cleanup cut commits.</param>
    /// <returns>An idempotent handle that disposes the published resource and unhooks the scope backstop.</returns>
    /// <exception cref="ObjectDisposedException">
    /// 本 scope 或其祖先在本次调用开始时已经处于卸载中（登记清理被拒）。若卸载是在登记之后、
    /// <paramref name="publish"/> 返回之前才开始的，本方法不抛异常，而是把发布出来的资源立即释放。
    /// </exception>
    public IDisposable OwnEffect(Func<IDisposable> publish)
    {
        ArgumentNullException.ThrowIfNull(publish);
        var owned = new OwnedEffect();
        var effect = Scope.RegisterEffect(
            owned.DisposeFromScopeAsync,
            static () => { },
            label: "owned-effect");
        owned.AttachEffect(effect);
        try
        {
            owned.Publish(publish);
        }
        catch
        {
            effect.Dispose();
            throw;
        }

        return owned;
    }

    /// <summary>
    /// Enters the exact authority required by this context's registration
    /// boundary. Registration helpers use this only around the synchronous
    /// subscription cut; the returned token must be disposed in LIFO order.
    /// Ordinary unbounded contexts return a no-op token.
    /// </summary>
    /// <param name="authority">The exact process-local boundary authority.</param>
    /// <returns>A LIFO token restoring the preceding authority.</returns>
    internal IDisposable EnterRegistrationAuthority(object authority)
        => RegistrationBoundary?.Enter(authority) ?? EmptyDisposable.Instance;

    // ---- events (scoped subscriptions) ----

    /// <summary>
    /// Registers a listener tied to this context's scope: it is removed when
    /// the scope is disposed. The returned subscription can also remove it early.
    /// </summary>
    public IDisposable On(string name, Action listener, bool prepend = false, DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="On(string, Action, bool)"/>
    public IDisposable On(string name, Func<ValueTask> listener, bool prepend = false, DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <summary>
    /// Registers a raw listener tied to this context's exact effect scope.
    /// </summary>
    public IDisposable On(
        string name,
        Func<object?[], ValueTask<object?>> listener,
        bool prepend = false,
        DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="On(string, Action, bool)"/>
    public IDisposable On<T1>(string name, Action<T1> listener, bool prepend = false, DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="On(string, Action, bool)"/>
    public IDisposable On<T1>(string name, Func<T1, ValueTask> listener, bool prepend = false, DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="On(string, Action, bool)"/>
    public IDisposable On<T1, T2>(string name, Action<T1, T2> listener, bool prepend = false, DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="On(string, Action, bool)"/>
    public IDisposable On<T1, T2>(string name, Func<T1, T2, ValueTask> listener, bool prepend = false, DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="On(string, Action, bool)"/>
    public IDisposable On<T1, T2, T3>(string name, Action<T1, T2, T3> listener, bool prepend = false, DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="On(string, Action, bool)"/>
    public IDisposable On<T1, T2, T3>(string name, Func<T1, T2, T3, ValueTask> listener, bool prepend = false, DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="On(string, Action, bool)"/>
    public IDisposable On<TResult>(string name, Func<ValueTask<TResult>> listener, bool prepend = false, DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="On(string, Action, bool)"/>
    public IDisposable On<T1, TResult>(string name, Func<T1, ValueTask<TResult>> listener, bool prepend = false, DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="On(string, Action, bool)"/>
    public IDisposable On<T1, TResult>(string name, Func<T1, TResult> listener, bool prepend = false, DispatchFilter? filter = null)
        => Tie(() => Events.On(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="EventService.OnWaterfall{TResult}"/>
    public IDisposable OnWaterfall<TResult>(
        string name,
        Func<Func<ValueTask<TResult>>, ValueTask<TResult>> listener,
        bool prepend = false,
        DispatchFilter? filter = null)
        => Tie(() => Events.OnWaterfall(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="EventService.OnWaterfall{T1, TResult}"/>
    public IDisposable OnWaterfall<T1, TResult>(
        string name,
        Func<T1, Func<ValueTask<TResult>>, ValueTask<TResult>> listener,
        bool prepend = false,
        DispatchFilter? filter = null)
        => Tie(() => Events.OnWaterfall(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="EventService.OnWaterfall{T1, T2, TResult}"/>
    public IDisposable OnWaterfall<T1, T2, TResult>(
        string name,
        Func<T1, T2, Func<ValueTask<TResult>>, ValueTask<TResult>> listener,
        bool prepend = false,
        DispatchFilter? filter = null)
        => Tie(() => Events.OnWaterfall(name, listener, prepend, filter, owner: this), $"on:{name}");

    /// <inheritdoc cref="EventService.Once(string, Action, bool)"/>
    public IDisposable Once(string name, Action listener, bool prepend = false)
        => Tie(() => Events.Once(name, listener, prepend, owner: this), $"on:{name}");

    /// <inheritdoc cref="EventService.Once{T1}(string, Action{T1}, bool)"/>
    public IDisposable Once<T1>(string name, Action<T1> listener, bool prepend = false)
        => Tie(() => Events.Once(name, listener, prepend, owner: this), $"on:{name}");

    /// <inheritdoc cref="EventService.Once(string, Func{ValueTask}, bool)"/>
    public IDisposable Once(string name, Func<ValueTask> listener, bool prepend = false)
        => Tie(() => Events.Once(name, listener, prepend, owner: this), $"on:{name}");

    /// <inheritdoc cref="EventService.Once{T1}(string, Func{T1, ValueTask}, bool)"/>
    public IDisposable Once<T1>(string name, Func<T1, ValueTask> listener, bool prepend = false)
        => Tie(() => Events.Once(name, listener, prepend, owner: this), $"on:{name}");

    /// <summary>
    /// Registers a one-shot raw listener tied to this context's exact effect scope.
    /// </summary>
    public IDisposable Once(
        string name,
        Func<object?[], ValueTask<object?>> listener,
        bool prepend = false)
        => Tie(() => Events.Once(name, listener, prepend, owner: this), $"on:{name}");

    /// <summary>
    /// 按精确 delegate 引用移除本 context 作用域（exact scope 及其后代 scope）注册的监听器。
    /// </summary>
    /// <remarks>
    /// 所有权受限（#1077）：只能撤销自己子树经 <c>On</c>/<c>Once</c>/<c>OnWaterfall</c> 注册的 hook，
    /// 不能摘除其他插件 scope 的同一 delegate 注册。被移除 hook 的 scope disposer 仍保留，
    /// scope 回收时幂等兜底。优先使用 <c>On</c> 返回的 <see cref="IDisposable"/> 提前摘除。
    /// </remarks>
    /// <param name="name">事件名。</param>
    /// <param name="listener">注册时传入的 exact delegate 实例。</param>
    public void Off(string name, Delegate listener) => _ = Events.Off(name, listener, this);

    /// <inheritdoc cref="EventService.EmitAsync"/>
    public ValueTask EmitAsync(string name, params object?[] args) => Events.EmitAsync(this, name, args);

    /// <inheritdoc cref="EventService.ParallelAsync"/>
    public ValueTask ParallelAsync(string name, params object?[] args) => Events.ParallelAsync(this, name, args);

    /// <inheritdoc cref="EventService.SerialAsync"/>
    public ValueTask<object?> SerialAsync(string name, params object?[] args) => Events.SerialAsync(this, name, args);

    /// <inheritdoc cref="EventService.BailAsync(string, object?[])"/>
    public ValueTask<object?> BailAsync(string name, params object?[] args) => Events.BailAsync(this, name, args);

    /// <inheritdoc cref="EventService.BailAsync{TResult}(string, object?[])"/>
    public ValueTask<TResult?> BailAsync<TResult>(string name, params object?[] args)
        where TResult : class
        => Events.BailAsync<TResult>(this, name, args);

    /// <inheritdoc cref="EventService.WaterfallAsync{TResult}"/>
    public ValueTask<TResult> WaterfallAsync<TResult>(
        string name,
        Func<ValueTask<TResult>> terminal,
        params object?[] args)
        => Events.WaterfallAsync(this, name, terminal, args);

    /// <summary>
    /// Whether this context is <paramref name="other"/> itself or an
    /// ancestor of it through the fork/scope chain.
    /// </summary>
    /// <param name="other">The context to test against.</param>
    public bool IsAncestorOf(Context other)
    {
        ArgumentNullException.ThrowIfNull(other);
        for (var scope = other.Scope; scope is not null; scope = scope.RuntimeParent)
        {
            if (ReferenceEquals(scope, Scope))
            {
                return true;
            }
        }

        return false;
    }

    private IDisposable Tie(Func<IDisposable> subscribe, string label)
    {
        RegistrationBoundary?.DemandEventRegistration();
        IDisposable? subscription = null;
        Scope.RegisterEffect(
            () =>
            {
                subscription!.Dispose();
                return ValueTask.CompletedTask;
            },
            () => subscription = subscribe(),
            label: label);
        return subscription!;
    }

    // ---- forking and plugins ----

    /// <summary>
    /// Creates a child context sharing the root registry and event bus, with its
    /// own effect scope parented to this context's scope.
    /// </summary>
    public Context Fork() => ForkCore(
        quiescence: null,
        Scope.CleanupCauses,
        PublicationBatch,
        RegistrationBoundary,
        Activation);

    /// <summary>
    /// Creates a child context whose complete subtree is constrained by
    /// <paramref name="registrationBoundary"/>. A context already inside a
    /// boundary may only inherit that same exact boundary.
    /// </summary>
    /// <param name="registrationBoundary">The exact subtree boundary.</param>
    /// <returns>The bounded child context.</returns>
    internal Context Fork(ContextRegistrationBoundary registrationBoundary)
    {
        ArgumentNullException.ThrowIfNull(registrationBoundary);
        if (RegistrationBoundary is not null
            && !ReferenceEquals(RegistrationBoundary, registrationBoundary))
        {
            throw new InvalidOperationException(
                "a bounded context cannot replace its registration authority");
        }

        return ForkCore(
            quiescence: null,
            Scope.CleanupCauses,
            PublicationBatch,
            registrationBoundary,
            Activation);
    }

    internal Context Fork(
        Task? quiescence,
        CleanupCauseSet cleanupCauses,
        ServicePublicationBatch publicationBatch,
        PluginHandle.Activation activation)
        => ForkCore(quiescence, cleanupCauses, publicationBatch, RegistrationBoundary, activation);

    private Context ForkCore(
        Task? quiescence,
        CleanupCauseSet? cleanupCauses,
        ServicePublicationBatch? publicationBatch,
        ContextRegistrationBoundary? registrationBoundary,
        PluginHandle.Activation? activation)
    {
        var scope = new EffectScope(null!, Scope, cleanupCauses);
        var fork = new Context(_runtimeRoot, scope, publicationBatch, registrationBoundary, activation);
        scope.Attach(fork);
        if (quiescence is not null)
        {
            scope.SetQuiescence(quiescence);
        }

        if (!Scope.TryAddChild(scope))
        {
            throw new ObjectDisposedException(GetType().FullName);
        }

        // Fork is synchronous, so the event cannot be awaited; contain listener
        // failures (route to internal/error, trace otherwise) instead of
        // dropping them into an unobserved task.
        Events.EmitContained(LifecycleEvents.Fork, fork);
        return fork;
    }

    /// <summary>
    /// 挂载 scope-owned 插件。所属 activation 尚未发布时，默认 required child
    /// 必须成功激活后父插件才可发布；缺少依赖立即失败，不能等待父插件未发布的服务。
    /// root 与已 active owner 的运行时挂载仍允许 Pending。
    /// </summary>
    /// <exception cref="ObjectDisposedException">当前 scope 已开始卸载。</exception>
    public PluginHandle Plugin(IPlugin plugin, object? config = null)
        => Plugin(plugin, PluginMountPolicy.Required, config);

    /// <summary>
    /// 显式选择 required 或 optional/reactive 子挂载。Optional 不加入父 activation
    /// settlement，但仍归 scope 回收并保留 lifecycle supervision。
    /// </summary>
    /// <param name="plugin">待挂载的插件。</param>
    /// <param name="policy">父 activation 对本次挂载的要求。</param>
    /// <param name="config">插件配置。</param>
    public PluginHandle Plugin(IPlugin plugin, PluginMountPolicy policy, object? config = null)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        if (!Enum.IsDefined(policy))
        {
            throw new ArgumentOutOfRangeException(nameof(policy));
        }

        var handle = new PluginHandle(this, plugin, config);
        Func<Task<Exception?>>? start = null;
        TaskCompletionSource<Exception?>? outcome = null;
        var parentRegistration = Scope.RegisterEffect(
            handle.DisposeAsync,
            () =>
            {
                outcome = policy == PluginMountPolicy.Required ? Activation?.RegisterChild(handle) : null;
                try
                {
                    start = _runtimeRoot.Registry.Track(handle, required: outcome is not null);
                }
                catch (Exception failure)
                {
                    if (outcome is not null)
                    {
                        Activation!.ReportChildFailure(failure);
                        outcome.TrySetResult(failure);
                    }

                    throw;
                }
            },
            label: $"plugin:{plugin.GetType().FullName}");
        handle.AttachToParent(parentRegistration);
        var settlement = start!();
        if (outcome is not null)
        {
            _ = CompleteChildAsync(settlement, outcome, Activation!);
        }

        return handle;
    }

    private static async Task CompleteChildAsync(
        Task<Exception?> settlement,
        TaskCompletionSource<Exception?> outcome,
        PluginHandle.Activation activation)
    {
        var failure = await settlement;
        if (failure is not null)
        {
            activation.ReportChildFailure(failure);
        }

        outcome.TrySetResult(failure);
    }

    /// <summary>Mounts a plugin of type <typeparamref name="TPlugin"/>.</summary>
    public PluginHandle Plugin<TPlugin>(object? config = null)
        where TPlugin : class, IPlugin, new()
        => Plugin(new TPlugin(), config);

    /// <summary>按显式子挂载策略创建插件；policy 与传入插件的 config 分别转发。</summary>
    /// <typeparam name="TPlugin">待创建的插件类型。</typeparam>
    /// <param name="policy">父 activation 对本次挂载的要求。</param>
    /// <param name="config">原样传给插件的配置。</param>
    public PluginHandle Plugin<TPlugin>(PluginMountPolicy policy, object? config = null)
        where TPlugin : class, IPlugin, new()
        => Plugin(new TPlugin(), policy, config);

    /// <summary>
    /// 显式 optional/reactive delegate 挂载：依赖齐备时激活、缺失时回收，
    /// 允许 Pending 且不加入父 activation settlement。示例：
    /// <c>ctx.Inject([typeof(A)], c => ...)</c>。失败仍受监督且归 scope 所有。
    /// </summary>
    public PluginHandle Inject(Type[] inject, Action<Context> apply)
        => Plugin(Cordis.Plugin.From(apply, inject), PluginMountPolicy.Optional);

    /// <inheritdoc cref="Inject(Type[], Action{Context})"/>
    public PluginHandle Inject(Type[] inject, Func<Context, ValueTask> apply)
        => Plugin(Cordis.Plugin.From(apply, inject), PluginMountPolicy.Optional);

    private sealed class EmptyDisposable : IDisposable
    {
        public static EmptyDisposable Instance { get; } = new();

        public void Dispose()
        {
        }
    }
}
