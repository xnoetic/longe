namespace Cordis.Hmr;

public sealed partial class HotReloadWatcher
{
    // 观察者表只经 OnError 写入，按 owner scope 自动回收（#1078）；写时复制，Report 无锁读快照。
    private readonly object _errorObserversGate = new();
    private ErrorObserver[] _errorObservers = [];

    private sealed class ErrorObserver(Action<string, Exception> handler)
    {
        public Action<string, Exception> Handler { get; } = handler;
    }

    /// <summary>
    /// Registers an error sink invoked (synchronously) on every failed reload,
    /// owned by <paramref name="owner"/>'s effect scope.
    /// Each handler is isolated: a throwing handler is reported as its own
    /// contained incident and never blocks other handlers or
    /// <c>internal/error</c>.
    /// </summary>
    /// <remarks>
    /// 取代旧的裸 C# <c>event Error</c>（#1078）：宿主寿命的 watcher 若以 event 持有插件
    /// delegate，未退订的 collectible ALC 插件会被钉住、永不回收。这里的订阅挂在
    /// <paramref name="owner"/> 的 scope 上——scope 回收即退订（「注册即回收」），返回值只是
    /// 提前摘除的手段。只需要失败事实的消费者也可以直接订阅 <c>internal/error</c>
    /// （source 前缀 <c>hmr:</c>）。
    /// </remarks>
    /// <param name="owner">订阅归属的 context；其 scope 回收时订阅自动移除。</param>
    /// <param name="handler">接收失败文件路径与异常的同步回调。</param>
    /// <returns>幂等的提前退订句柄。</returns>
    /// <exception cref="ObjectDisposedException"><paramref name="owner"/> 的 scope 已开始卸载。</exception>
    public IDisposable OnError(Context owner, Action<string, Exception> handler)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(handler);
        var observer = new ErrorObserver(handler);
        lock (_errorObserversGate)
        {
            Volatile.Write(ref _errorObservers, [.. _errorObservers, observer]);
        }

        IDisposable scopeRegistration;
        try
        {
            scopeRegistration = owner.Scope.OnDispose(() => RemoveErrorObserver(observer), "hmr:error-observer");
        }
        catch
        {
            RemoveErrorObserver(observer);
            throw;
        }

        return new ErrorSubscription(this, observer, scopeRegistration);
    }

    /// <summary>当前登记的错误观察者数量（测试与诊断用）。</summary>
    internal int ErrorObserverCountForTesting => Volatile.Read(ref _errorObservers).Length;

    private void RemoveErrorObserver(ErrorObserver observer)
    {
        lock (_errorObserversGate)
        {
            Volatile.Write(
                ref _errorObservers,
                _errorObservers.Where(item => !ReferenceEquals(item, observer)).ToArray());
        }
    }

    private sealed class ErrorSubscription(
        HotReloadWatcher watcher,
        ErrorObserver observer,
        IDisposable scopeRegistration) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            watcher.RemoveErrorObserver(observer);
            scopeRegistration.Dispose();
        }
    }
}
