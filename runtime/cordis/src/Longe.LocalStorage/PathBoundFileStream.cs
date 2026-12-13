using Microsoft.Win32.SafeHandles;

namespace Longe.LocalStorage;

internal sealed class PathBoundFileStream : FileStream
{
    private readonly string _name;
    private readonly Action<SafeFileHandle>? _releaseBeforeClose;
    private SafeFileHandle? _heldHandle;

    /// <param name="releaseBeforeClose">
    /// 需要在 descriptor 真正 close 之前执行的释放动作（POSIX 独占打开的 flock 解锁）；
    /// 仅在基类完成 flush 并交还其 handle 引用之后调用一次，dispose、async dispose 与
    /// finalizer 三条路径都覆盖。
    /// </param>
    internal PathBoundFileStream(
        SafeFileHandle handle,
        string path,
        FileAccess access,
        bool isAsync,
        Action<SafeFileHandle>? releaseBeforeClose = null)
        : base(handle, access, bufferSize: 4096, isAsync)
    {
        _name = Path.GetFullPath(path);
        if (releaseBeforeClose is null)
        {
            return;
        }

        // 额外持有一次 SafeHandle 引用：基类 dispose 释放自己的引用后 descriptor 仍未 close，
        // 释放动作因此总是作用于这个 exact descriptor，不会落到被复用的 descriptor 编号上。
        var added = false;
        handle.DangerousAddRef(ref added);
        if (added)
        {
            _releaseBeforeClose = releaseBeforeClose;
            _heldHandle = handle;
        }
    }

    public override string Name => _name;

    // 顺序固定为：基类 flush 缓冲并交还 handle 引用 → 释放动作 → 交还额外引用，由 SafeHandle
    // 执行 close(2)。同步 dispose 与 finalizer（Dispose(false)）都经过这里。
    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            ReleaseHeldHandle();
        }
    }

    // .NET 10 的派生 FileStream DisposeAsync 经 Stream.DisposeAsync 回到 Dispose(true)，这里的
    // 收口只在该内部路由变化时兜底：否则额外引用会让 descriptor 与锁一直留到 GC。
    public override async ValueTask DisposeAsync()
    {
        try
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            ReleaseHeldHandle();
        }
    }

    private void ReleaseHeldHandle()
    {
        if (Interlocked.Exchange(ref _heldHandle, null) is not { } handle)
        {
            return;
        }

        try
        {
            _releaseBeforeClose!(handle);
        }
        finally
        {
            handle.DangerousRelease();
        }
    }
}
