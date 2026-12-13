using Microsoft.Win32.SafeHandles;

namespace Longe.LocalStorage;

/// <summary>将 workspace containment、逐级 no-follow traversal 与 bounded exact-file read 绑定为一次操作。</summary>
public static class BoundedPathRead
{
    /// <summary>
    /// 从 <paramref name="root"/> 开始逐段打开路径；任何 link、非目录祖先、owner/ACL 边界或
    /// identity replacement 都会 fail closed，最终 bytes 只从 verified parent 下的 exact file handle 读取。
    /// </summary>
    public static ValueTask<byte[]> ReadFileAsync(
        string root,
        string path,
        int maxBytes,
        CancellationToken cancellation = default)
        => ReadFileAsync(root, path, maxBytes, cancellation, beforeRead: null);

    /// <summary>
    /// 读取一个只经原子替换（staging + rename）发布的文件：与 <see cref="ReadFileAsync(string, string, int, CancellationToken)"/>
    /// 执行完全相同的 traversal、owner/type/link 与 exact-handle 复核，区别只在一种失败的处置——
    /// 末段名字在 exact read 期间被<b>整体重绑定</b>到另一个对象（目录 authority 链此刻仍然一致，
    /// 打开的旧对象自身既未增长也未改写）时，从头重新执行一次完整的 bounded read，
    /// 至多 <paramref name="maxAttempts"/> 次。每次成功返回的 bytes 都来自一个从检查到返回始终未变的
    /// exact 对象，即某个完整发布版本；原地改写、增长、类型/owner/link 违规、祖先目录替换以及重读预算
    /// 耗尽都按原规则抛出 <see cref="LocalPathSecurityException"/>（或 size <see cref="IOException"/>），
    /// 不降级、不吞掉。
    /// </summary>
    public static ValueTask<byte[]> ReadPublishedFileAsync(
        string root,
        string path,
        int maxBytes,
        int maxAttempts,
        CancellationToken cancellation = default)
        => ReadPublishedFileAsync(root, path, maxBytes, maxAttempts, cancellation, beforeRead: null);

    internal static async ValueTask<byte[]> ReadPublishedFileAsync(
        string root,
        string path,
        int maxBytes,
        int maxAttempts,
        CancellationToken cancellation,
        Action<int>? beforeRead)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);
        for (var attempt = 1; ; attempt++)
        {
            var current = attempt;
            try
            {
                return await ReadFileAsync(
                    root,
                    path,
                    maxBytes,
                    cancellation,
                    beforeRead is null ? null : () => beforeRead(current)).ConfigureAwait(false);
            }
            catch (LocalPathSecurityException failure) when (
                failure.IsTargetReplacement && attempt < maxAttempts)
            {
                // 只有「末段名字整体换成另一个对象」可重读；其余失败（含预算耗尽时的最后一次替换）原样上抛。
            }
        }
    }

    internal static async ValueTask<byte[]> ReadFileAsync(
        string root,
        string path,
        int maxBytes,
        CancellationToken cancellation,
        Action? beforeRead)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        cancellation.ThrowIfCancellationRequested();

        var fullRoot = Path.GetFullPath(root);
        var target = Path.GetFullPath(path, fullRoot);
        var rootPrefix = Path.TrimEndingDirectorySeparator(fullRoot) + Path.DirectorySeparatorChar;
        if (string.Equals(target, fullRoot, StringComparison.Ordinal)
            || !target.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"path escapes bounded local authority: {path}");
        }

        PathSecurity.RequireOwnerControlledDirectoryChain(fullRoot);
        var rootEntry = PathSecurity.Inspect(fullRoot);
        PathSecurity.Require(rootEntry, LocalEntryKind.Directory, fullRoot);
        RequireStableDirectoryAuthority(rootEntry, fullRoot);

        var relative = Path.GetRelativePath(fullRoot, target);
        var components = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (components.Length == 0 || components.Any(component => component is "." or ".."))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"path escapes bounded local authority: {path}");
        }

        var authorities = new List<DirectoryAuthority>(components.Length);
        FileStream? stream = null;
        try
        {
            var currentPath = fullRoot;
            var currentHandle = OpenRoot(fullRoot);
            authorities.Add(new DirectoryAuthority(fullRoot, currentHandle, rootEntry));
            Validate(authorities[^1]);

            for (var index = 0; index < components.Length - 1; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                var component = components[index];
                currentPath = Path.Combine(currentPath, component);
                var initialChild = InspectAt(currentHandle, component, currentPath);
                PathSecurity.Require(initialChild, LocalEntryKind.Directory, currentPath);
                RequireStableDirectoryAuthority(initialChild, currentPath);
                var childHandle = OpenDirectoryAt(currentHandle, component, currentPath);
                var childEntry = Inspect(childHandle);
                PathSecurity.Require(childEntry, LocalEntryKind.Directory, currentPath);
                RequireStableDirectoryAuthority(childEntry, currentPath);
                var atParent = InspectAt(currentHandle, component, currentPath);
                PathSecurity.Require(atParent, LocalEntryKind.Directory, currentPath);
                if (!initialChild.SameObject(childEntry) || !childEntry.SameObject(atParent))
                {
                    throw Changed(currentPath);
                }

                authorities.Add(new DirectoryAuthority(currentPath, childHandle, childEntry));
                currentHandle = childHandle;
                Validate(authorities[^2]);
                Validate(authorities[^1]);
            }

            cancellation.ThrowIfCancellationRequested();
            var fileName = components[^1];
            var filePath = Path.Combine(currentPath, fileName);
            var initial = InspectAt(currentHandle, fileName, filePath);
            // 末段 link 与祖先 link 分流：末段是「目标不是 regular file」（上游 read link
            // 命中目标），祖先 link 仍属于 authority traversal 的策略拒绝。
            if (initial.Kind == LocalEntryKind.ReparsePoint)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.ReparsePointTarget,
                    $"bounded read target is a link: {filePath}");
            }

            PathSecurity.Require(initial, LocalEntryKind.RegularFile, filePath);
            var fileHandle = OpenFileAt(currentHandle, fileName, filePath);
            stream = new ExactFileStream(fileHandle, filePath);
            var opened = PathSecurity.Inspect(stream);
            PathSecurity.Require(opened, LocalEntryKind.RegularFile, filePath);
            var afterOpen = InspectAt(currentHandle, fileName, filePath);
            if (afterOpen.Kind == LocalEntryKind.ReparsePoint)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.ReparsePointTarget,
                    $"bounded read target is a link: {filePath}");
            }

            PathSecurity.Require(afterOpen, LocalEntryKind.RegularFile, filePath);
            if (!initial.SameObject(opened) || !opened.SameObject(afterOpen))
            {
                throw Replaced(authorities, filePath);
            }

            foreach (var authority in authorities)
            {
                Validate(authority);
            }

            var length = stream.Length;
            var lastWrite = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            if (length > maxBytes)
            {
                throw new IOException($"file exceeds {maxBytes} bytes: {filePath}");
            }

            var bytes = new byte[checked((int)length)];
            beforeRead?.Invoke();
            await stream.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
            // 初始长度不是 EOF 证明；必须额外读一个 byte，不能把并发增长截成合法结果。
            if (await stream.ReadAsync(new byte[1], cancellation).ConfigureAwait(false) != 0)
            {
                if (stream.Length > maxBytes)
                    throw new IOException($"file exceeds {maxBytes} bytes: {filePath}");
                throw Changed(filePath);
            }
            if (stream.Length != length || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != lastWrite)
                throw Changed(filePath);
            var afterRead = PathSecurity.Inspect(stream);
            PathSecurity.Require(afterRead, LocalEntryKind.RegularFile, filePath);
            var atReturn = InspectAt(currentHandle, fileName, filePath);
            if (atReturn.Kind == LocalEntryKind.ReparsePoint)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.ReparsePointTarget,
                    $"bounded read target is a link: {filePath}");
            }

            PathSecurity.Require(atReturn, LocalEntryKind.RegularFile, filePath);
            if (!opened.SameObject(afterRead))
            {
                throw Changed(filePath);
            }

            if (!opened.SameObject(atReturn))
            {
                throw Replaced(authorities, filePath);
            }

            foreach (var authority in authorities)
            {
                Validate(authority);
            }

            return bytes;
        }
        finally
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }

            for (var index = authorities.Count - 1; index >= 0; index--)
            {
                authorities[index].Handle.Dispose();
            }
        }
    }

    private static SafeFileHandle OpenRoot(string path)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.LockDirectory(path)
            : UnixPathSecurity.OpenDirectory(path);

    private static SafeFileHandle OpenDirectoryAt(SafeFileHandle parent, string name, string path)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.OpenDirectoryAt(parent, name, path)
            : UnixPathSecurity.OpenDirectoryAt(parent, name, path);

    private static SafeFileHandle OpenFileAt(SafeFileHandle parent, string name, string path)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.OpenFileAt(parent, name, path)
            : UnixPathSecurity.OpenFileAt(parent, name, path);

    private static LocalEntry Inspect(SafeFileHandle handle)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.Inspect(handle)
            : UnixPathSecurity.Inspect(handle);

    private static LocalEntry InspectAt(SafeFileHandle parent, string name, string path)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.InspectAt(parent, name, path)
            : UnixPathSecurity.InspectAt(parent, name);

    private static void Validate(DirectoryAuthority authority)
    {
        var opened = Inspect(authority.Handle);
        PathSecurity.Require(opened, LocalEntryKind.Directory, authority.Path);
        RequireStableDirectoryAuthority(opened, authority.Path);
        var atPath = PathSecurity.Inspect(authority.Path);
        PathSecurity.Require(atPath, LocalEntryKind.Directory, authority.Path);
        RequireStableDirectoryAuthority(atPath, authority.Path);
        if (!authority.Entry.SameObject(opened) || !opened.SameObject(atPath))
        {
            throw Changed(authority.Path);
        }
    }

    private static void RequireStableDirectoryAuthority(LocalEntry entry, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsPathSecurity.RequireStableDirectoryAuthority(entry, path);
        }
        else
        {
            UnixPathSecurity.RequireStableDirectoryAuthority(entry, path);
        }
    }

    private static LocalPathSecurityException Changed(string path)
        => new(
            LocalPathSecurityFailure.IdentityChanged,
            $"bounded local path changed during exact read: {path}");

    /// <summary>
    /// 末段名字已绑定到另一个 regular file：先复核整条目录 authority 链（链变化按普通
    /// <see cref="Changed"/> fail closed），链仍一致才标记为「整体替换」，供
    /// <see cref="ReadPublishedFileAsync(string, string, int, int, CancellationToken)"/> 有界重读。
    /// 对 <see cref="ReadFileAsync(string, string, int, CancellationToken)"/> 的调用方，failure 与消息不变。
    /// </summary>
    private static LocalPathSecurityException Replaced(
        List<DirectoryAuthority> authorities, string path)
    {
        foreach (var authority in authorities)
        {
            Validate(authority);
        }

        return new(
            LocalPathSecurityFailure.IdentityChanged,
            $"bounded local path changed during exact read: {path}",
            targetReplacement: true);
    }

    private sealed record DirectoryAuthority(string Path, SafeFileHandle Handle, LocalEntry Entry);

    private sealed class ExactFileStream(SafeFileHandle handle, string path)
        // Windows OpenFileAt 经 NtOpenFile 打开时未设置 FILE_SYNCHRONOUS_IO_*，
        // 因而是异步句柄；Unix openat 仍是同步描述符。其余 exact-entry 校验不变。
        : FileStream(handle, FileAccess.Read, bufferSize: 4096, isAsync: OperatingSystem.IsWindows())
    {
        private readonly string _path = path;

        public override string Name => _path;
    }
}
