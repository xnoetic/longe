namespace Cordis.Loader;

/// <summary>
/// 应用启动就绪信号（K68/dsh #4964）：只有启动成功提交（挂载 + 审计 + StartAsync
/// 完成）后才翻转的就绪门面。宿主（AppBoot）在挂载前 provide，成功路径末尾
/// <see cref="Commit"/>；关心"不要过早接单"的组件（如 remote.mux upgrade）经
/// <see cref="OnReady"/> 挂回调并把返回的退订挂进自己的 EffectScope。
/// 嵌入式宿主不提供本服务时按"立即就绪"处理。
/// </summary>
public interface IAppReady
{
    /// <summary>启动是否已提交。</summary>
    bool IsReady { get; }

    /// <summary>注册就绪回调；已就绪则同步触发。返回的 <see cref="IDisposable"/>
    /// 退订未触发的回调，挂进调用方 EffectScope 使插件卸载不再被唤起。</summary>
    IDisposable OnReady(Action callback);

    /// <summary>提交启动成功；幂等，首个调用者翻转并同步触发全部等待回调。</summary>
    void Commit();
}

/// <summary><see cref="IAppReady"/> 的默认实现（AppBoot 持有并提交）。</summary>
/// <remarks>
/// 每个挂起订阅持有 Pending → Fired / Disposed 的一次性状态，两条迁移都在同一把锁内
/// 判定：<see cref="Commit"/> 只在把订阅从 Pending 认领为 Fired 之后才调用回调，退订只在
/// 把 Pending 改为 Disposed 时摘除。因此退订返回之后回调绝不会再开始（即使 Commit 已在
/// 遍历中），一个回调抛出也不会吞掉其余回调——全部回调触发后再聚合抛出。形式化模型见
/// <c>formal/lean/LongeFormal/Loader/AppReady.lean</c>。
/// </remarks>
public sealed class AppReady : IAppReady
{
    private readonly object _gate = new();
    private List<Subscription>? _pending = [];

    /// <inheritdoc />
    public bool IsReady { get; private set; }

    /// <inheritdoc />
    public IDisposable OnReady(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
        {
            if (!IsReady)
            {
                var subscription = new Subscription(callback, this);
                _pending!.Add(subscription);
                return subscription;
            }
        }

        // 已就绪：在锁外同步内联触发，回调可安全重入本对象。
        callback();
        return new Subscription(null, this);
    }

    /// <inheritdoc />
    public void Commit()
    {
        List<Subscription>? subscriptions;
        lock (_gate)
        {
            if (IsReady)
            {
                return;
            }

            IsReady = true;
            subscriptions = _pending;
            _pending = null;
        }

        if (subscriptions is null)
        {
            return;
        }

        List<Exception>? failures = null;
        foreach (var subscription in subscriptions)
        {
            // 逐个认领：认领前已退订的回调不再触发。
            if (!subscription.TryClaimFire(out var callback))
            {
                continue;
            }

            try
            {
                callback();
            }
            catch (Exception failure)
            {
                (failures ??= []).Add(failure);
            }
        }

        if (failures is { Count: 1 })
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        if (failures is { Count: > 1 })
        {
            throw new AggregateException("One or more app-ready callbacks failed.", failures);
        }
    }

    private sealed class Subscription(Action? callback, AppReady owner) : IDisposable
    {
        // 仅在 owner._gate 内读写：非 null 即 Pending。
        private Action? _callback = callback;

        internal bool TryClaimFire(out Action callback)
        {
            lock (owner._gate)
            {
                callback = _callback!;
                if (_callback is null)
                {
                    return false;
                }

                _callback = null;
                return true;
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_callback is null)
                {
                    return;
                }

                _callback = null;
                owner._pending?.Remove(this);
            }
        }
    }
}
