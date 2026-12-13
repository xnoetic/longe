namespace Cordis;

/// <summary>
/// Base class for long-lived services. A service starts when the application
/// becomes ready (<see cref="Context.StartAsync"/>) — or immediately when the
/// root is already ready — and stops when the owning scope is disposed. The
/// start registration is atomic (<see cref="Context.RunWhenReady"/>): a
/// service constructed concurrently with root startup always starts exactly
/// once and can never miss the ready drain.
/// </summary>
public abstract class CordisService
{
    /// <summary>Creates a service owned by <paramref name="context"/>.</summary>
    protected CordisService(Context context)
    {
        Context = context;
        var identity = $"{GetType().FullName}#scope{context.Scope.ScopeId}:{Guid.NewGuid():N}";
        var correlation = new LifecycleCorrelation(
            $"service-start:{identity}",
            LifecycleIdentityKind.Service,
            identity,
            context.Scope.ScopeId,
            LifecycleOperationKind.ServiceStart);
        context.OnDispose(StopAsync, "service:stop");
        _ = ReportStartOutcomeAsync(context, correlation);
    }

    private async Task ReportStartOutcomeAsync(
        Context context,
        LifecycleCorrelation correlation)
    {
        try
        {
            await context.RunWhenReady(StartAsync, correlation);
            context.Events.EmitContained(LifecycleEvents.ServiceStarted, GetType().FullName);
        }
        catch (OperationCanceledException)
        {
            // The owning scope was disposed before the root became ready;
            // the service never started and has nothing to report.
        }
        catch (Exception ex)
        {
            context.Events.EmitContained(
                LifecycleEvents.Error,
                ex,
                "service/start",
                correlation);
        }
    }

    /// <summary>The context this service was constructed on.</summary>
    public Context Context { get; }

    /// <summary>Called when the application becomes ready.</summary>
    public virtual ValueTask StartAsync() => default;

    /// <summary>Called when the owning scope is disposed.</summary>
    public virtual ValueTask StopAsync() => default;
}

/// <summary>
/// A <see cref="CordisService"/> that registers itself in the registry under
/// its concrete type — in two phases, so the registry never exposes a
/// half-constructed instance.
/// </summary>
/// <remarks>
/// <para>
/// 两段式发布（#1078）：构造函数只建立生命周期绑定，<b>不</b>进入 registry；派生构造
/// 完成后由创建方调用 <see cref="Publish"/>（通常 <c>new MyService(ctx).Publish()</c>），
/// 此时依赖方 <c>Require&lt;TSelf&gt;()</c> 与激活图收敛看到的一定是完整对象。
/// 旧实现在基类构造中 <c>Provide(this)</c>，派生字段尚未初始化服务就已可见并触发依赖插件激活。
/// </para>
/// <para>
/// 要暴露接口键，同样在构造完成后调用 <c>Context.Provide&lt;IMyContract&gt;(service)</c>。
/// 基类 <see cref="CordisService"/> 的启动登记仍在构造期进行：root 已 ready 时
/// <see cref="CordisService.StartAsync"/> 可能在派生构造函数体执行前被调用，派生类的
/// <c>StartAsync</c> 不得假定构造函数体已运行。
/// </para>
/// </remarks>
public abstract class CordisService<TSelf> : CordisService
    where TSelf : CordisService<TSelf>
{
    private ServiceRegistration? _registration;

    /// <summary>Creates a service owned by <paramref name="context"/> without publishing it.</summary>
    protected CordisService(Context context) : base(context)
    {
    }

    /// <summary>
    /// 本实例在 <see cref="Publish"/> 后持有的服务登记；未发布时为 <see langword="null"/>。
    /// </summary>
    public ServiceRegistration? Registration => Volatile.Read(ref _registration);

    /// <summary>
    /// 两段式的第二段：以 <typeparamref name="TSelf"/> 为键把已完整构造的自身发布到 owner scope。
    /// </summary>
    /// <returns>本实例，便于 <c>new MyService(ctx).Publish()</c> 链式创建。</returns>
    /// <exception cref="InvalidOperationException">本实例已经发布过，或该键已被其他提供者占用。</exception>
    /// <exception cref="ObjectDisposedException">owner scope 已开始卸载。</exception>
    public TSelf Publish()
    {
        var self = (TSelf)(object)this;
        if (Volatile.Read(ref _registration) is not null)
        {
            throw new InvalidOperationException(
                $"Service '{typeof(TSelf).FullName}' has already been published.");
        }

        var registration = Context.Provide<TSelf>(self);
        if (Interlocked.CompareExchange(ref _registration, registration, null) is not null)
        {
            // 并发重复发布：Registry 已按键拒绝第二个提供者，这里只是兜底。
            throw new InvalidOperationException(
                $"Service '{typeof(TSelf).FullName}' has already been published.");
        }

        return self;
    }
}
