using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Longe.Fs;
using Longe.LocalStorage;

using Longe.Sandbox;

namespace Longe.Fs.Local;

/// <summary>Host-filesystem implementation of <see cref="IFileSystem"/>. Not a sandbox.</summary>
public sealed partial class LocalFileSystem(string? defaultCwd = null, TimeProvider? timeProvider = null) :
    IFileSystem,
    IWorldBound,
    IFsIdentityObservationSource
{
    /// <inheritdoc />
    public string WorldId => "local";

    /// <inheritdoc />
    public string? ProcessPathFromHostPath(string hostPath)
        => Path.IsPathFullyQualified(hostPath) ? Path.GetFullPath(hostPath) : null;

    private readonly string _defaultCwd = defaultCwd ?? Directory.GetCurrentDirectory();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, PathGate> _locks = new(StringComparer.Ordinal);
    private readonly object _locksGate = new();
    // 本异步流当前持有的 per-key 临界区：<see cref="SemaphoreSlim"/> 没有再入检测，
    // 观察者回调等路径在持锁状态下再次进入带锁操作会把自己排在自己后面（同 key）
    // 或跨 key 互等成环——用它在 acquire 前检出并把死锁变成可见拒绝。
    private readonly AsyncLocal<string?> _heldKey = new();
    private readonly object _observerGate = new();
    private readonly HashSet<Action<FsIdentityObservation>> _observers = [];

    /// <inheritdoc />
    public IDisposable Observe(Action<FsIdentityObservation> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        lock (_observerGate)
        {
            _observers.Add(observer);
        }

        return new ObservationSubscription(this, observer);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 回调在观察点同步派发：单个观察者失败不阻断同批其余观察者，首个异常在派发完
    /// 后沿调用方传播（观察侧错误保持可见）。观察者不得在本回调里再次进入本 provider
    /// 的带锁操作（Stat/List/Read*/Write*/Edit*）——per-key 信号量无再入检测，嵌套
    /// 获取以 <c>FS_DENIED</c> 拒绝。
    /// </remarks>
    public void Report(FsIdentityObservation observation)
    {
        Action<FsIdentityObservation>[] observers;
        lock (_observerGate)
        {
            observers = _observers.ToArray();
        }

        Exception? firstFailure = null;
        foreach (var observer in observers)
        {
            try
            {
                observer(observation);
            }
            catch (Exception ex)
            {
                firstFailure ??= ex;
            }
        }

        if (firstFailure is not null)
        {
            ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="FsTarget.TargetKey"/> 是 realpath 身份（dsh <c>resolveLocalTarget</c>）：同一文件经
    /// 祖先链接、链接链或大小写别名到达都得到同一个 key；缺席目标按最近已存在祖先的 realpath 接回
    /// 缺席后缀，创建前后不变。父段不是目录、POSIX 的 <c>..</c> 越过缺席目录都以
    /// <c>FS_NOT_FOUND</c> 拒绝。
    /// </remarks>
    public ValueTask<FsTarget> ResolveAsync(string path, string? cwd = null, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        cancellation.ThrowIfCancellationRequested();
        try
        {
            var display = DisplayPathOf(ExpandHomePrefix(path), cwd ?? _defaultCwd);
            return ValueTask.FromResult(new FsTarget(LocalRealPath.Canonicalize(display), display));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Map(ex);
        }
    }

    /// <inheritdoc />
    public async ValueTask PreflightWriteAsync(FsTarget target, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var current = await ResolveAsync(target.DisplayPath, cancellation: cancellation).ConfigureAwait(false);
        if (!string.Equals(current.TargetKey, target.TargetKey, StringComparison.Ordinal))
        {
            throw new FsException(FsErrorCodes.Denied, "file target changed after write preflight");
        }
    }

    public async ValueTask<FsTarget> ResolveWithinAsync(
        string path,
        string root,
        CancellationToken cancellation = default)
        => (await ResolveWithinAuthorityAsync(path, root, cancellation).ConfigureAwait(false)).Target;

    private async ValueTask<(FsTarget Authority, FsTarget Target)> ResolveWithinAuthorityAsync(
        string path,
        string root,
        CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        var rootTarget = await ResolveAsync(root, root, cancellation).ConfigureAwait(false);
        // 相对路径锚在 root 的展示拼写上：有界读取按同一拼写逐段 no-follow 校验，
        // 越界判定仍比较 realpath key。
        var target = await ResolveAsync(path, rootTarget.DisplayPath, cancellation).ConfigureAwait(false);
        // 根目录（"/"、"C:\\"）trim 后仍带分隔符，再拼一个会产生 "//" 前缀把全部
        // 目标判成越界——以分隔符结尾的 rootKey 直接当 prefix 用。
        var rootKey = Path.TrimEndingDirectorySeparator(rootTarget.TargetKey);
        var rootPrefix = rootKey.EndsWith(Path.DirectorySeparatorChar)
            ? rootKey
            : rootKey + Path.DirectorySeparatorChar;
        if (!string.Equals(target.TargetKey, rootTarget.TargetKey, StringComparison.Ordinal)
            && !target.TargetKey.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            throw new FsException(
                FsErrorCodes.Denied,
                $"path escapes workspace authority: {path}");
        }

        return (rootTarget, target);
    }

    /// <inheritdoc />
    public async ValueTask<FsInfo?> StatAsync(FsTarget target, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellation.ThrowIfCancellationRequested();
        return await WithLock(target.TargetKey, () =>
        {
            if (!PathExists(target.TargetKey))
            {
                return Task.FromResult<FsInfo?>(null);
            }

            var info = Info(target.TargetKey);
            Report(new FsIdentityObservation(target.TargetKey, info.Version, FsIdentityObservationKind.Stat));
            return Task.FromResult<FsInfo?>(info);
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<FsPathInfo?> LstatAsync(string path, string? cwd = null, CancellationToken cancellation = default)
    {
        // 上游 lstat 的空串语义：whitespace-only path 按 absent 拒绝（FS_NOT_FOUND），
        // 不是参数错。
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new FsException(FsErrorCodes.NotFound, "file path must be a non-empty string");
        }

        cancellation.ThrowIfCancellationRequested();
        string full;
        try
        {
            // 与 resolve 共用同一展示拼写（dsh 4c7b6902：resolve 与 lstat 共享 native rooting）。
            full = DisplayPathOf(ExpandHomePrefix(path), cwd ?? _defaultCwd);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FsException(FsErrorCodes.NotFound, $"unresolvable path: {path}", ex);
        }
        catch (DirectoryNotFoundException)
        {
            // POSIX `..` 越过缺席目录或穿过非目录：entry 缺席（上游 lstat 对 ENOENT/ENOTDIR 同样返回缺席）。
            return ValueTask.FromResult<FsPathInfo?>(null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Map(ex);
        }

        LocalPathEntryKind? kind;
        try
        {
            kind = LocalPathProbe.InspectKind(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Map(ex);
        }

        if (kind is null)
        {
            return ValueTask.FromResult<FsPathInfo?>(null);
        }

        // 元数据走 BCL 的 no-follow 面（.NET 的 FileSystemInfo 基于 lstat）：链接汇报
        // 链接自身的 size/mtime，缺席竞态下回落到只剩类别。
        FileSystemInfo entry = kind == LocalPathEntryKind.Directory
            ? new DirectoryInfo(full)
            : new FileInfo(full);
        long? size = null;
        string? version = null;
        try
        {
            entry.Refresh();
            if (entry.Exists)
            {
                size = entry is FileInfo file ? file.Length : null;
                version = VersionOf(entry.LastWriteTimeUtc, size ?? 0);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 探查与元数据之间 entry 消失或不可读：只带类别结论返回。
        }

        var type = kind switch
        {
            LocalPathEntryKind.RegularFile => FsPathEntryType.File,
            LocalPathEntryKind.Directory => FsPathEntryType.Directory,
            LocalPathEntryKind.SymbolicLink => FsPathEntryType.Symlink,
            _ => FsPathEntryType.Other,
        };
        return ValueTask.FromResult<FsPathInfo?>(new FsPathInfo(version, type, size));
    }

    /// <inheritdoc />
    public bool Contains(FsTarget root, FsTarget target)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(target);
        // 两端都是已 canonical 的 provider key，直接做前缀判定（dsh `contains` 的
        // `relative(processPath(parent), processPath(child))` 等价）。
        var relative = Path.GetRelativePath(root.TargetKey, target.TargetKey);
        return relative == "."
            || (relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !Path.IsPathRooted(relative));
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<FsDirEntry>> ListAsync(FsTarget target, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellation.ThrowIfCancellationRequested();
        return await WithLock(target.TargetKey, () =>
        {
            if (!PathExists(target.TargetKey))
            {
                throw new FsException(FsErrorCodes.NotFound, $"not found: {target.DisplayPath}");
            }

            if (!Directory.Exists(target.TargetKey))
            {
                throw new FsException(FsErrorCodes.NotDirectory, $"not a directory: {target.DisplayPath}");
            }

            try
            {
                var entries = new List<FsDirEntry>();
                foreach (var path in Directory.EnumerateFileSystemEntries(target.TargetKey).Order(StringComparer.Ordinal))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(path);
                    var canonical = LocalRealPath.Canonicalize(path);
                    var child = new FsTarget(canonical, path);
                    var info = PathExists(canonical) ? Info(canonical) : null;
                    entries.Add(new FsDirEntry(
                        name,
                        info?.Type ?? FsEntryType.Other,
                        child,
                        info?.Version,
                        info?.Size));
                }

                return Task.FromResult<IReadOnlyList<FsDirEntry>>(entries);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Map(ex);
            }
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<byte[]> ReadBytesAsync(FsTarget target, int maxBytes, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        return await WithLock(target.TargetKey, async () =>
        {
            var bytes = await ReadFileBytesAsync(target, maxBytes, cancellation).ConfigureAwait(false);
            ReportRead(target);
            return bytes;
        }, cancellation).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<byte[]> ReadBytesWithinAsync(
        string path,
        string root,
        int maxBytes,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        try
        {
            var (authority, target) = await ResolveWithinAuthorityAsync(path, root, cancellation)
                .ConfigureAwait(false);
            Report(new FsIdentityObservation(
                target.TargetKey,
                null,
                FsIdentityObservationKind.BoundedRead));
            var bytes = await BoundedPathRead.ReadFileAsync(
                authority.DisplayPath,
                target.DisplayPath,
                maxBytes,
                cancellation).ConfigureAwait(false);
            var info = Info(target.DisplayPath);
            Report(new FsIdentityObservation(
                target.TargetKey,
                info.Version,
                FsIdentityObservationKind.Read));
            return bytes;
        }
        catch (FsException)
        {
            throw;
        }
        catch (LocalPathSecurityException ex)
        {
            // 与 ReadFileBytesAsync 同一分流：末段缺席/形态错误不是策略拒绝；
            // 祖先 link、owner/ACL 与 identity 竞争仍归为 authority 拒绝。
            var code = ex.Failure switch
            {
                LocalPathSecurityFailure.Missing => FsErrorCodes.NotFound,
                LocalPathSecurityFailure.UnexpectedType or LocalPathSecurityFailure.ReparsePointTarget
                    => FsErrorCodes.NotRegularFile,
                _ => FsErrorCodes.Denied,
            };
            throw new FsException(
                code,
                $"bounded read refused path outside stable workspace authority: {path}",
                ex);
        }
        catch (IOException ex) when (ex.Message.StartsWith("file exceeds ", StringComparison.Ordinal))
        {
            throw new FsException(FsErrorCodes.TooLarge, ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Map(ex);
        }
    }

    /// <inheritdoc />
    public async ValueTask<byte[]> ReadByteRangeAsync(
        FsTarget target,
        long offset,
        int length,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return await WithLock(target.TargetKey, async () =>
        {
            cancellation.ThrowIfCancellationRequested();
            RequireFile(target);
            var bytes = length == 0
                ? []
                : await ReadWindowAsync(target, offset, length, cancellation).ConfigureAwait(false);
            ReportRead(target);
            return bytes;
        }, cancellation).ConfigureAwait(false);
    }

    private static async ValueTask<byte[]> ReadWindowAsync(
        FsTarget target,
        long offset,
        int length,
        CancellationToken cancellation)
    {
        try
        {
            await using var stream = RegularFileReader.OpenRead(target.TargetKey);
            var buffer = new byte[length];
            var total = 0;
            while (total < length)
            {
                var count = await RandomAccess.ReadAsync(
                    stream.SafeFileHandle,
                    buffer.AsMemory(total),
                    offset + total,
                    cancellation).ConfigureAwait(false);
                if (count == 0)
                {
                    break;
                }

                total += count;
            }

            return total == length ? buffer : buffer[..total];
        }
        catch (LocalPathSecurityException ex) when (ex.Failure is LocalPathSecurityFailure.Missing
            or LocalPathSecurityFailure.UnexpectedType or LocalPathSecurityFailure.ReparsePoint)
        {
            throw new FsException(ex.Failure == LocalPathSecurityFailure.Missing
                ? FsErrorCodes.NotFound : FsErrorCodes.NotRegularFile, ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Map(ex);
        }
    }

    /// <inheritdoc />
    public async ValueTask<string> ReadTextAsync(FsTarget target, int? maxBytes = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (maxBytes is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        return await WithLock(target.TargetKey, async () =>
        {
            var bytes = await ReadFileBytesAsync(target, maxBytes, cancellation).ConfigureAwait(false);
            var text = DecodeText(bytes, target.DisplayPath);
            ReportRead(target);
            return text;
        }, cancellation).ConfigureAwait(false);
    }

    private void ReportRead(FsTarget target)
    {
        try
        {
            Report(new FsIdentityObservation(target.TargetKey, Info(target.TargetKey).Version, FsIdentityObservationKind.Read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Map(ex);
        }
    }

    private async ValueTask<byte[]> ReadFileBytesAsync(FsTarget target, int? maxBytes, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        RequireFile(target);
        try
        {
            await using var stream = RegularFileReader.OpenRead(target.TargetKey);
            if (maxBytes is { } cap && stream.Length > cap)
            {
                throw new FsException(FsErrorCodes.TooLarge, $"file exceeds {cap} bytes: {target.DisplayPath}");
            }

            using var output = new MemoryStream();
            if (maxBytes is not { } limit)
            {
                await stream.CopyToAsync(output, cancellation).ConfigureAwait(false);
            }
            else
            {
                var buffer = new byte[Math.Min(81920, limit)];
                while (output.Length < limit)
                {
                    var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - output.Length)), cancellation).ConfigureAwait(false);
                    if (count == 0)
                    {
                        return output.ToArray();
                    }
                    output.Write(buffer, 0, count);
                }

                if (await stream.ReadAsync(buffer.AsMemory(0, 1), cancellation).ConfigureAwait(false) != 0)
                {
                    throw new FsException(FsErrorCodes.TooLarge, $"file exceeds {limit} bytes: {target.DisplayPath}");
                }
            }

            return output.ToArray();
        }
        catch (LocalPathSecurityException ex) when (ex.Failure is LocalPathSecurityFailure.Missing
            or LocalPathSecurityFailure.UnexpectedType or LocalPathSecurityFailure.ReparsePoint)
        {
            throw new FsException(ex.Failure == LocalPathSecurityFailure.Missing
                ? FsErrorCodes.NotFound : FsErrorCodes.NotRegularFile, ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Map(ex);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// 线性化点是 <see cref="OwnerOnlyPath.DeleteFileStrict"/> 在 stable parent 上的 no-replace quarantine
    /// rename：只有目录项仍指向删除前捕获的 exact regular file 时才移除，replacement、链接或类型变化
    /// fail closed（<c>FS_STALE_VERSION</c>）。<paramref name="expectedVersion"/> 在 per-target 临界区内
    /// 经 identity + 版本 + 内容摘要复核；临界区外进程对同一 inode 的原地改写不在该版本约束内。
    /// </remarks>
    public async ValueTask<FsDeleteOutcome> DeleteFileAsync(
        FsTarget target,
        string? expectedVersion = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return await WithLock(target.TargetKey, async () =>
        {
            cancellation.ThrowIfCancellationRequested();
            ValidateDisplaySpelling(target);
            if (Directory.Exists(target.TargetKey))
            {
                throw new FsException(FsErrorCodes.NotRegularFile, $"not a regular file: {target.DisplayPath}");
            }

            if (!File.Exists(target.TargetKey))
            {
                throw new FsException(FsErrorCodes.NotFound, $"not found: {target.DisplayPath}");
            }

            var guarded = expectedVersion is null ? null : CaptureExistingExpectation(target, expectedVersion);
            LocalPathIdentity identity;
            try
            {
                identity = guarded?.Identity ?? OwnerOnlyPath.CaptureFile(target.TargetKey, tightenPermissions: false);
            }
            catch (LocalPathSecurityException ex)
            {
                throw ex.Failure switch
                {
                    LocalPathSecurityFailure.Missing => new FsException(FsErrorCodes.NotFound, $"not found: {target.DisplayPath}", ex),
                    LocalPathSecurityFailure.UnexpectedType or LocalPathSecurityFailure.ReparsePoint
                        => new FsException(FsErrorCodes.NotRegularFile, $"not a regular file: {target.DisplayPath}", ex),
                    _ => new FsException(FsErrorCodes.StaleVersion, $"target changed before deletion: {target.DisplayPath}", ex),
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Map(ex);
            }

            Report(new FsIdentityObservation(target.TargetKey, expectedVersion, FsIdentityObservationKind.Delete));
            string? before;
            try
            {
                var bytes = guarded is null
                    ? await File.ReadAllBytesAsync(target.TargetKey, cancellation).ConfigureAwait(false)
                    : await ReadGuardedFileAsync(target, guarded, cancellation).ConfigureAwait(false);
                before = DecodeText(bytes, target.DisplayPath);
            }
            catch (FsException ex) when (ex.Code == FsErrorCodes.NotText)
            {
                before = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Map(ex);
            }

            cancellation.ThrowIfCancellationRequested();
            try
            {
                OwnerOnlyPath.DeleteFileStrict(target.TargetKey, identity);
            }
            catch (LocalPathSecurityException ex) when (ex.Failure == LocalPathSecurityFailure.Missing)
            {
                throw new FsException(FsErrorCodes.NotFound, $"target disappeared before deletion: {target.DisplayPath}", ex);
            }
            catch (LocalPathSecurityException ex)
            {
                throw new FsException(FsErrorCodes.StaleVersion, $"target changed before deletion: {target.DisplayPath}", ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Map(ex);
            }

            Report(new FsIdentityObservation(target.TargetKey, null, FsIdentityObservationKind.Committed));
            return new FsDeleteOutcome(before);
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<FsEditOutcome> EditTextAsync(
        FsTarget target,
        FsEditRequest edit,
        string? expectedVersion = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(edit);
        return await WithLock(target.TargetKey, async () =>
        {
            cancellation.ThrowIfCancellationRequested();
            ValidateDisplaySpelling(target);
            if (!File.Exists(target.TargetKey))
            {
                throw new FsException(FsErrorCodes.StaleVersion, $"target is absent: {target.DisplayPath}");
            }

            var guardedTarget = expectedVersion is null
                ? null
                : CaptureExistingExpectation(target, expectedVersion);
            var expectation = guardedTarget?.Publication ?? AtomicFileTargetExpectation.Any;

            Report(new FsIdentityObservation(
                target.TargetKey,
                expectedVersion,
                FsIdentityObservationKind.Edit));

            var bytes = guardedTarget is null
                ? await File.ReadAllBytesAsync(target.TargetKey, cancellation).ConfigureAwait(false)
                : await ReadGuardedFileAsync(target, guardedTarget, cancellation).ConfigureAwait(false);
            var before = DecodeText(bytes, target.DisplayPath);
            var normalizedOld = edit.OldString.Replace("\r\n", "\n", StringComparison.Ordinal);
            var normalizedNew = edit.NewString.Replace("\r\n", "\n", StringComparison.Ordinal);
            var count = CountOccurrences(before, normalizedOld);
            if (count == 0)
            {
                throw new FsException(FsErrorCodes.EditNotFound, $"edit text not found in {target.DisplayPath}");
            }

            if (count > 1 && !edit.ReplaceAll)
            {
                throw new FsException(FsErrorCodes.AmbiguousEdit, $"edit matched {count} times in {target.DisplayPath}");
            }

            var after = edit.ReplaceAll
                ? before.Replace(normalizedOld, normalizedNew, StringComparison.Ordinal)
                : ReplaceOnce(before, normalizedOld, normalizedNew);
            var outcome = await PublishAsync(target, Encoding.UTF8.GetBytes(after), exists: true, expectation, cancellation).ConfigureAwait(false);
            Report(new FsIdentityObservation(
                target.TargetKey,
                outcome.Version,
                FsIdentityObservationKind.Committed));
            return new FsEditOutcome(outcome.Version, before, after);
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<IFileSystemWatch> WatchAsync(
        FsTarget target,
        FsWatchOptions? options = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellation.ThrowIfCancellationRequested();
        if (!Directory.Exists(target.TargetKey))
        {
            throw new FsException(
                target.TargetKey is not null && File.Exists(target.TargetKey)
                    ? FsErrorCodes.NotDirectory
                    : FsErrorCodes.NotFound,
                $"watch root is not an existing directory: {target.DisplayPath}");
        }

        var watch = new LocalFileSystemWatch(target.TargetKey, options, _timeProvider);
        return ValueTask.FromResult<IFileSystemWatch>(watch);
    }

    /// <inheritdoc />
    public ValueTask<IAsyncDisposable> WatchTargetAsync(
        FsTarget target,
        Action<Exception?> changed,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(changed);
        cancellation.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IAsyncDisposable>(
            LocalFileSystemTargetWatch.Open(target.TargetKey, changed));
    }

    private async Task<T> WithLock<T>(string key, Func<Task<T>> action, CancellationToken cancellation = default)
    {
        // 本异步流已持有一把 per-key 临界区（观察者回调里再入带锁 fs 操作是唯一
        // 到达路径）：SemaphoreSlim 无再入检测，等待会把自己排在自己后面或跨 key
        // 互等成环——fail fast，把死锁变成可见拒绝。
        if (_heldKey.Value is not null)
        {
            throw new FsException(
                FsErrorCodes.Denied,
                $"reentrant filesystem critical section denied: {key}");
        }

        PathGate gate;
        lock (_locksGate)
        {
            gate = _locks.GetOrAdd(key, _ => new PathGate());
            gate.Users++;
        }

        var acquired = false;
        try
        {
            await gate.Semaphore.WaitAsync(cancellation).ConfigureAwait(false);
            acquired = true;
            _heldKey.Value = key;
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _heldKey.Value = null;
            lock (_locksGate)
            {
                gate.Users--;
                if (acquired)
                {
                    gate.Semaphore.Release();
                }

                // 最后一个持锁/等锁者离开时摘除条目——新使用者再建干净信号量，
                // 字典不会随 touch 过的路径数无界增长。
                if (gate.Users == 0)
                {
                    _locks.TryRemove(key, out _);
                }
            }
        }
    }

    private sealed class PathGate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    /// <summary>
    /// display 词法拼写的一次性守卫：display 拼写不得在末段是链接/reparse point，
    /// 也不得穿透未受信的祖先链接。守卫只挡拼写，不参与任何观察、复核或落笔——
    /// 之后全部操作钉在 canonical <see cref="FsTarget.TargetKey"/> 上，display 拼写
    /// 中途被换绑不会再把写引到另一个文件。
    /// </summary>
    private static void ValidateDisplaySpelling(FsTarget target)
    {
        try
        {
            OwnerOnlyPath.ValidateFileIfExists(target.DisplayPath, tightenPermissions: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Map(ex);
        }
    }

    private void RequireFile(FsTarget target)
    {
        if (!PathExists(target.TargetKey))
        {
            throw new FsException(FsErrorCodes.NotFound, $"not found: {target.DisplayPath}");
        }

        if (Directory.Exists(target.TargetKey))
        {
            throw new FsException(FsErrorCodes.NotRegularFile, $"not a regular file: {target.DisplayPath}");
        }

        if (!File.Exists(target.TargetKey))
        {
            throw new FsException(FsErrorCodes.NotRegularFile, $"not a regular file: {target.DisplayPath}");
        }
    }

    /// <summary>
    /// 调用方路径的绝对展示拼写（dsh <c>localDisplayPath</c>）。POSIX 上 <c>..</c> 按物理语义跨过链接：
    /// 上游把含 <c>..</c> 的原始拼写直接交给内核，而这里经 DisplayPath 原子发布、.NET 与 LocalStorage
    /// 又会把 <c>..</c> 词法折叠，所以把最后一个 <c>..</c> 之前的前缀解析成物理目录，其后的拼写
    /// （包括末段链接）原样保留；前缀的词法拼写指向同一目录时沿用词法拼写。Windows 保留原生词法归一化。
    /// </summary>
    /// <summary>
    /// 把调用方给出的路径开头的 <c>~</c> 换成宿主用户主目录（上游 #6550 <c>expandHomePrefix</c>）：
    /// <c>~</c> 与 <c>~/</c> 全平台识别，<c>~\</c> 只在 Windows 识别；<c>~user</c> 与后续段里的 <c>~</c> 保持字面。
    /// 其余拼写保留，父段遍历仍按物理路径解析。只用于请求路径，永不用于目录项名。
    /// </summary>
    /// <param name="path">模型、插件或其他调用方请求的路径。</param>
    /// <returns>替换了主目录前缀的路径；不匹配时原样返回。</returns>
    public static string ExpandHomePrefix(string path)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
            || (OperatingSystem.IsWindows() && path.StartsWith("~\\", StringComparison.Ordinal)))
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
        }

        return path;
    }

    private static string DisplayPathOf(string path, string cwd)
    {
        var lexical = Path.GetFullPath(path, cwd);
        if (OperatingSystem.IsWindows())
        {
            return lexical;
        }

        var segments = (Path.IsPathRooted(path) ? path : $"{cwd}/{path}").Split('/');
        var last = Array.LastIndexOf(segments, "..");
        if (last < 0)
        {
            return lexical;
        }

        var prefix = string.Join('/', segments, 0, last + 1);
        var physical = LocalRealPath.Canonicalize(prefix);
        var lexicalPrefix = Path.GetFullPath(prefix);
        var directory = physical;
        try
        {
            if (string.Equals(LocalRealPath.Canonicalize(lexicalPrefix), physical, StringComparison.Ordinal))
            {
                directory = lexicalPrefix;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 词法前缀不可解析：它与物理前缀显然不是同一目录，保留物理拼写。
        }

        var rest = string.Join('/', segments[(last + 1)..].Where(segment => segment.Length != 0));
        return rest.Length == 0 ? directory : Path.GetFullPath(rest, directory);
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    private static FsInfo Info(string path)
    {
        if (Directory.Exists(path))
        {
            var dir = new DirectoryInfo(path);
            return new(VersionOf(dir.LastWriteTimeUtc, 0), FsEntryType.Directory);
        }

        var file = new FileInfo(path);
        if (!file.Exists)
        {
            return new(VersionOf(DateTime.UnixEpoch, 0), FsEntryType.Other);
        }

        return new(VersionOf(file.LastWriteTimeUtc, file.Length), FsEntryType.File, file.Length);
    }

    private static string VersionOf(DateTime utc, long size)
        => $"{utc.Ticks:x}-{size:x}";

    private static GuardedTargetExpectation CaptureExistingExpectation(
        FsTarget target,
        string expectedVersion)
    {
        try
        {
            var identity = OwnerOnlyPath.CaptureFile(
                target.TargetKey,
                tightenPermissions: false);
            var current = Info(target.TargetKey);
            OwnerOnlyPath.ValidateFile(
                target.TargetKey,
                identity,
                tightenPermissions: false);
            if (!string.Equals(current.Version, expectedVersion, StringComparison.Ordinal))
            {
                throw new FsException(
                    FsErrorCodes.StaleVersion,
                    $"stale version for {target.DisplayPath}");
            }

            var digest = CaptureDigest(target, identity);
            var afterDigest = Info(target.TargetKey);
            OwnerOnlyPath.ValidateFile(
                target.TargetKey,
                identity,
                tightenPermissions: false);
            if (!string.Equals(afterDigest.Version, expectedVersion, StringComparison.Ordinal))
            {
                throw new FsException(
                    FsErrorCodes.StaleVersion,
                    $"stale version for {target.DisplayPath}");
            }

            return new GuardedTargetExpectation(
                identity,
                expectedVersion,
                digest,
                AtomicFileTargetExpectation.Existing(
                    identity,
                    candidate => MatchesGuardedContent(
                        candidate,
                        identity,
                        expectedVersion,
                        digest)));
        }
        catch (FsException)
        {
            throw;
        }
        catch (LocalPathSecurityException ex)
            when (ex.Failure is LocalPathSecurityFailure.Missing
                or LocalPathSecurityFailure.IdentityChanged)
        {
            throw new FsException(
                FsErrorCodes.StaleVersion,
                $"guarded target changed while its version was validated: {target.DisplayPath}",
                ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Map(ex);
        }
    }

    private static async Task<byte[]> ReadGuardedFileAsync(
        FsTarget target,
        GuardedTargetExpectation expectation,
        CancellationToken cancellation)
    {
        try
        {
            await using var stream = OwnerOnlyPath.OpenFile(
                target.TargetKey,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.Asynchronous | FileOptions.SequentialScan,
                tightenPermissions: false);
            OwnerOnlyPath.ValidateFile(
                stream,
                expectation.Identity,
                tightenPermissions: false);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellation).ConfigureAwait(false);
            OwnerOnlyPath.ValidateFile(
                stream,
                expectation.Identity,
                tightenPermissions: false);
            var bytes = buffer.ToArray();
            var digest = SHA256.HashData(bytes);
            if (!CryptographicOperations.FixedTimeEquals(digest, expectation.Digest))
            {
                throw StaleGuardedTarget(target);
            }

            ValidateGuardedTarget(target, expectation);
            return bytes;
        }
        catch (FsException)
        {
            throw;
        }
        catch (LocalPathSecurityException ex)
        {
            throw StaleGuardedTarget(target, ex);
        }
        catch (Exception readFailure) when (readFailure is IOException or UnauthorizedAccessException)
        {
            try
            {
                ValidateGuardedTarget(target, expectation);
            }
            catch (FsException validationFailure)
                when (validationFailure.Code == FsErrorCodes.StaleVersion)
            {
                throw;
            }

            throw Map(readFailure);
        }
    }

    private static void ValidateGuardedTarget(
        FsTarget target,
        GuardedTargetExpectation expectation)
    {
        try
        {
            OwnerOnlyPath.ValidateFile(
                target.TargetKey,
                expectation.Identity,
                tightenPermissions: false);
            var current = Info(target.TargetKey);
            OwnerOnlyPath.ValidateFile(
                target.TargetKey,
                expectation.Identity,
                tightenPermissions: false);
            if (!string.Equals(current.Version, expectation.Version, StringComparison.Ordinal))
            {
                throw StaleGuardedTarget(target);
            }

            if (!MatchesGuardedContent(
                    target.TargetKey,
                    expectation.Identity,
                    expectation.Version,
                    expectation.Digest))
            {
                throw StaleGuardedTarget(target);
            }
        }
        catch (FsException)
        {
            throw;
        }
        catch (LocalPathSecurityException ex)
        {
            throw StaleGuardedTarget(target, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Map(ex);
        }
    }

    private static FsException StaleGuardedTarget(FsTarget target, Exception? inner = null)
        => new(
            FsErrorCodes.StaleVersion,
            $"guarded target changed while its content was read: {target.DisplayPath}",
            inner);

    private static byte[] CaptureDigest(FsTarget target, LocalPathIdentity identity)
    {
        using var stream = OwnerOnlyPath.OpenFile(
            target.TargetKey,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.SequentialScan,
            tightenPermissions: false);
        OwnerOnlyPath.ValidateFile(stream, identity, tightenPermissions: false);
        var digest = SHA256.HashData(stream);
        OwnerOnlyPath.ValidateFile(stream, identity, tightenPermissions: false);
        OwnerOnlyPath.ValidateFile(target.TargetKey, identity, tightenPermissions: false);
        return digest;
    }

    private static bool MatchesGuardedContent(
        string candidate,
        LocalPathIdentity identity,
        string version,
        byte[] digest)
    {
        var target = new FsTarget(candidate, candidate);
        if (!string.Equals(Info(candidate).Version, version, StringComparison.Ordinal))
        {
            return false;
        }

        var current = CaptureDigest(target, identity);
        return CryptographicOperations.FixedTimeEquals(current, digest)
            && string.Equals(Info(candidate).Version, version, StringComparison.Ordinal);
    }

    private static string DecodeText(byte[] bytes, string display)
    {
        if (bytes.AsSpan().IndexOf((byte)0) >= 0)
        {
            throw new FsException(FsErrorCodes.NotText, $"not UTF-8 text: {display}");
        }

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
        }
        catch (DecoderFallbackException ex)
        {
            throw new FsException(FsErrorCodes.NotText, $"not UTF-8 text: {display}", ex);
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = 0; (index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0; index += Math.Max(1, value.Length))
        {
            count++;
        }

        return count;
    }

    private static string ReplaceOnce(string text, string oldString, string newString)
    {
        var index = text.IndexOf(oldString, StringComparison.Ordinal);
        return string.Concat(text.AsSpan(0, index), newString, text.AsSpan(index + oldString.Length));
    }

    private void StopObserving(Action<FsIdentityObservation> observer)
    {
        lock (_observerGate)
        {
            _observers.Remove(observer);
        }
    }

    private sealed class ObservationSubscription(
        LocalFileSystem owner,
        Action<FsIdentityObservation> observer) : IDisposable
    {
        private LocalFileSystem? _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.StopObserving(observer);
        }
    }

    private sealed record GuardedTargetExpectation(
        LocalPathIdentity Identity,
        string Version,
        byte[] Digest,
        AtomicFileTargetExpectation Publication);

    private static FsException Map(Exception ex)
        => ex switch
        {
            // 与读路径同一分流：末段缺席/形态错误不是策略拒绝（NotFound/NotRegularFile），
            // owner/ACL 边界归为 Denied，identity 竞争归为 StaleVersion——写路径不再把
            // 它们压平成 FS_IO_ERROR。
            LocalPathSecurityException security => security.Failure switch
            {
                LocalPathSecurityFailure.Missing
                    => new FsException(FsErrorCodes.NotFound, security.Message, security),
                LocalPathSecurityFailure.ReparsePoint
                    or LocalPathSecurityFailure.ReparsePointTarget
                    or LocalPathSecurityFailure.UnexpectedType
                    => new FsException(FsErrorCodes.NotRegularFile, security.Message, security),
                LocalPathSecurityFailure.IdentityChanged
                    => new FsException(FsErrorCodes.StaleVersion, security.Message, security),
                _ => new FsException(FsErrorCodes.Denied, security.Message, security),
            },
            UnauthorizedAccessException => new FsException(FsErrorCodes.PermissionDenied, ex.Message, ex),
            DirectoryNotFoundException or FileNotFoundException => new FsException(FsErrorCodes.NotFound, ex.Message, ex),
            _ => new FsException(FsErrorCodes.IoError, ex.Message, ex),
        };
}
