namespace Longe.Fs;

/// <summary>
/// Storage primitives in one execution world. The default local provider does
/// not claim sandbox containment.
/// </summary>
public interface IFileSystem
{
    /// <summary>把绝对宿主路径映射到本执行世界；无法访问时返回 null，不猜测远程路径。</summary>
    string? ProcessPathFromHostPath(string hostPath) => null;

    /// <summary>Resolves a path into a stable target. Relative paths use <paramref name="cwd"/>.</summary>
    ValueTask<FsTarget> ResolveAsync(string path, string? cwd = null, CancellationToken cancellation = default);

    /// <summary>
    /// 在一个 authority root 内解析目标；任何规范化后的越界都以 <c>FS_DENIED</c> 拒绝。
    /// </summary>
    ValueTask<FsTarget> ResolveWithinAsync(
        string path,
        string root,
        CancellationToken cancellation = default)
        => throw new FsException(FsErrorCodes.Denied, "this execution world does not support authority-root resolution");

    /// <summary>在不产生文件系统副作用的前提下核验目标可写权限；不支持的执行世界必须 fail closed。</summary>
    ValueTask PreflightWriteAsync(FsTarget target, CancellationToken cancellation = default)
        => throw new FsException(FsErrorCodes.Denied, "this execution world does not support write preflight");

    /// <summary>Returns metadata, or <see langword="null"/> when the target is absent.</summary>
    ValueTask<FsInfo?> StatAsync(FsTarget target, CancellationToken cancellation = default);

    /// <summary>
    /// Probes a path without following its final component when it is a symbolic
    /// link — lstat semantics. Unlike <see cref="StatAsync"/>, which operates on
    /// a resolved <see cref="FsTarget"/> (final links already followed), this
    /// probe can report <see cref="FsPathEntryType.Symlink"/> so consumers with
    /// trust-boundary rules can reject a link before resolving it.
    /// </summary>
    /// <param name="path">absolute path, or relative to <paramref name="cwd"/>.</param>
    /// <param name="cwd">base for relative paths; the provider default when <see langword="null"/>.</param>
    /// <param name="cancellation">aborts the probe.</param>
    /// <returns>path-entry metadata, or <see langword="null"/> when the entry is absent.</returns>
    ValueTask<FsPathInfo?> LstatAsync(string path, string? cwd = null, CancellationToken cancellation = default);

    /// <summary>
    /// Whether <paramref name="root"/> contains <paramref name="target"/> — the
    /// target equals the root or sits beneath it. Both operands are provider
    /// targets (canonical keys); containment is a pure identity comparison, not
    /// a filesystem probe.
    /// </summary>
    bool Contains(FsTarget root, FsTarget target);

    /// <summary>Lists direct directory children in stable name order.</summary>
    ValueTask<IReadOnlyList<FsDirEntry>> ListAsync(FsTarget target, CancellationToken cancellation = default);

    /// <summary>Reads a regular file as bytes. A positive cap is required; exceeding it fails with <c>FS_TOO_LARGE</c> rather than truncating.</summary>
    ValueTask<byte[]> ReadBytesAsync(FsTarget target, int maxBytes, CancellationToken cancellation = default);

    /// <summary>
    /// 在一个 authority root 内读取 regular file，并把 containment 验证与 exact entry read 绑定；
    /// provider 必须拒绝 ancestor link 与验证期间的 path replacement。
    /// </summary>
    ValueTask<byte[]> ReadBytesWithinAsync(
        string path,
        string root,
        int maxBytes,
        CancellationToken cancellation = default)
        => throw new FsException(FsErrorCodes.Denied, "this execution world does not support exact authority-root reads");

    /// <summary>
    /// Reads the byte window <c>[offset, offset + length)</c> of a regular file as raw
    /// bytes with no decoding or binary rejection: shorter when the file ends inside
    /// the window and empty when <paramref name="offset"/> lies at or past its end.
    /// The window is the bound, not the file — a provider transfers at most
    /// <paramref name="length"/> bytes of content beyond the skip to
    /// <paramref name="offset"/> and never buffers the whole file, so the caller's cap
    /// on <paramref name="length"/> is the guard against unbounded buffering.
    /// </summary>
    /// <param name="target">the resolved target to read.</param>
    /// <param name="offset">the 0-based first byte; non-negative.</param>
    /// <param name="length">the largest byte count; non-negative; zero returns an empty array.</param>
    /// <param name="cancellation">aborts the read.</param>
    /// <returns>the window's bytes, at most <paramref name="length"/> long.</returns>
    ValueTask<byte[]> ReadByteRangeAsync(
        FsTarget target,
        long offset,
        int length,
        CancellationToken cancellation = default);

    /// <summary>Reads a regular UTF-8 text file. <paramref name="maxBytes"/> fails with <c>FS_TOO_LARGE</c> instead of truncating.</summary>
    ValueTask<string> ReadTextAsync(FsTarget target, int? maxBytes = null, CancellationToken cancellation = default);

    /// <summary>
    /// 按原字节原子发布整个文件，使用与文本写入相同的权限与版本约束。
    /// 调用期间调用者须保持缓冲区不变，不支持二进制写入的执行世界拒绝该操作。
    /// </summary>
    ValueTask<FsBytesWriteOutcome> WriteBytesAsync(
        FsTarget target,
        ReadOnlyMemory<byte> content,
        FsWriteIntent? intent = null,
        CancellationToken cancellation = default)
        => throw new FsException(FsErrorCodes.Denied, "this execution world does not support binary writes");

    /// <summary>Atomically creates or replaces a text file.</summary>
    ValueTask<FsWriteOutcome> WriteTextAsync(
        FsTarget target,
        string content,
        FsWriteIntent? intent = null,
        CancellationToken cancellation = default);

    /// <summary>
    /// 删除一个 regular file（<c>apply_patch</c> 的 delete 与 move 源端）。<paramref name="expectedVersion"/>
    /// 非空时必须在线性化点前与当前版本一致，否则以 <c>FS_STALE_VERSION</c> 拒绝；目标缺失报
    /// <c>FS_NOT_FOUND</c>，非 regular file 报 <c>FS_NOT_REGULAR_FILE</c>。不支持的执行世界 fail closed。
    /// </summary>
    /// <param name="target">已解析的目标。</param>
    /// <param name="expectedVersion">删除前必须仍成立的版本；<see langword="null"/> 不做版本约束。</param>
    /// <param name="cancellation">线性化点之前生效的取消。</param>
    /// <returns>被删除文件的 LF 文本（非文本时为 <see langword="null"/>）。</returns>
    ValueTask<FsDeleteOutcome> DeleteFileAsync(
        FsTarget target,
        string? expectedVersion = null,
        CancellationToken cancellation = default)
        => throw new FsException(FsErrorCodes.Denied, "this execution world does not support file deletion");

    /// <summary>Applies a literal edit inside one per-target critical section.</summary>
    ValueTask<FsEditOutcome> EditTextAsync(
        FsTarget target,
        FsEditRequest edit,
        string? expectedVersion = null,
        CancellationToken cancellation = default);

    /// <summary>
    /// 递归监视 <paramref name="target"/> 目录下的文件变化，返回一个可枚举的变化流。
    /// 变化按静默窗口聚合成 <see cref="FsChangeSet"/> 批次；缓冲有界，溢出时发出单一
    /// <c>Overflowed</c> 批并重置。只有本地文件系统 provider 实现该能力；远程执行世界
    /// （sandbox 等）抛 <see cref="NotSupportedException"/>，不静默降级。
    /// </summary>
    /// <param name="target">监视根（目录）。相对路径以监视根归一。</param>
    /// <param name="options">聚合窗口与单批上限；<see langword="null"/> 使用 provider 默认。</param>
    /// <param name="cancellation">建立监视时的取消令牌。</param>
    /// <returns>一个 <see cref="IFileSystemWatch"/>；枚举它以消费变化批次，Dispose 停止监视。</returns>
    ValueTask<IFileSystemWatch> WatchAsync(
        FsTarget target,
        FsWatchOptions? options = null,
        CancellationToken cancellation = default);

    /// <summary>
    /// 单目标失效缝（上游 <c>fs.watch</c> 同构）。文件目标监视父目录非递归、只放行该
    /// 路径的事件；目录目标监视其直接子项。任何事件（含缓冲溢出）都折成一次
    /// <c>changed(null)</c> 失效——watcher 不判断事实，由调用方 re-stat 决定
    /// change 帧的形状；watcher 自身的失败经 <c>changed(exception)</c> 上报。
    /// </summary>
    /// <remarks>
    /// 不支持的 provider（sandbox 等远程执行世界）沿用缺省实现抛
    /// <see cref="NotSupportedException"/>，不静默降级——face 把建立失败折叠为
    /// <c>watch-unsupported</c>，与上游 <c>fs.watch</c> 抛错同路径。
    /// </remarks>
    /// <param name="target">监视目标（canonical）。</param>
    /// <param name="changed">失效回调；<see langword="null"/> 表示一次失效。</param>
    /// <param name="cancellation">建立监视时的取消令牌。</param>
    /// <returns>监视 handle；Dispose 停止监视并释放底层 watcher。</returns>
    ValueTask<IAsyncDisposable> WatchTargetAsync(
        FsTarget target,
        Action<Exception?> changed,
        CancellationToken cancellation = default)
        => throw new NotSupportedException("filesystem provider does not support target watching");
}
