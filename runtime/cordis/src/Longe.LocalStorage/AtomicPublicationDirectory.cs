using Microsoft.Win32.SafeHandles;

namespace Longe.LocalStorage;

/// <summary>把原子发布 syscall 绑定到已验证的 exact parent directory。</summary>
internal sealed class AtomicPublicationDirectory : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly LocalEntry _expected;
    private readonly bool _requirePrivate;

    private AtomicPublicationDirectory(
        string path,
        SafeFileHandle handle,
        LocalEntry expected,
        bool requirePrivate)
    {
        Path = path;
        _handle = handle;
        _expected = expected;
        _requirePrivate = requirePrivate;
    }

    internal string Path { get; }

    /// <summary>绑定到 stable authority 的父目录句柄；供 <see cref="OwnerOnlyPath"/> 级
    /// 包装在同一 assembly 内做 parent-bound 原子 rename。</summary>
    internal SafeFileHandle Handle => _handle;

    internal static AtomicPublicationDirectory Open(
        string path,
        LocalEntry expected,
        bool requirePrivate)
    {
        var full = System.IO.Path.GetFullPath(path);
        SafeFileHandle? handle = null;
        try
        {
            handle = OperatingSystem.IsWindows()
                ? WindowsPathSecurity.LockDirectory(full)
                : UnixPathSecurity.OpenDirectory(full);
            var opened = InspectHandle(handle);
            PathSecurity.Require(opened, LocalEntryKind.Directory, full);
            if (!expected.SameObject(opened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic publication parent changed before stable authority capture: {full}");
            }

            if (requirePrivate && !PathSecurity.IsPrivate(opened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"atomic publication parent is not owner-only at stable authority capture: {full}");
            }

            var authority = new AtomicPublicationDirectory(full, handle, expected, requirePrivate);
            handle = null;
            authority.ValidatePath();
            return authority;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    internal LocalEntry Inspect(string name)
    {
        RequireSingleName(name);
        return OperatingSystem.IsWindows()
            ? PathSecurity.Inspect(System.IO.Path.Combine(Path, name))
            : UnixPathSecurity.InspectAt(_handle, name);
    }

    /// <summary>
    /// 只复核 stable handle 仍指向捕获时的同一 directory inode（不校验路径链与权限）：
    /// 用于 rollback 场景——此时 quarantine parent 的权限/路径可能已被破坏，不能再走
    /// <see cref="ValidatePath"/>，但只要 inode 没变，handle-bound rename 仍作用于正确目录。
    /// </summary>
    internal bool AuthorityObjectUnchanged()
        => InspectHandle(_handle).SameObject(_expected);

    internal void ValidatePath()
    {
        PathSecurity.RequireOwnerControlledDirectoryChain(Path);
        var opened = InspectHandle(_handle);
        PathSecurity.Require(opened, LocalEntryKind.Directory, Path);
        var atPath = PathSecurity.Inspect(Path);
        PathSecurity.Require(atPath, LocalEntryKind.Directory, Path);
        if (!_expected.SameObject(opened) || !opened.SameObject(atPath))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic publication parent no longer matches its stable authority: {Path}");
        }

        if (_requirePrivate && (!PathSecurity.IsPrivate(opened) || !PathSecurity.IsPrivate(atPath)))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"atomic publication parent permissions changed around the syscall: {Path}");
        }
    }

    internal static bool MoveFileNoReplace(
        AtomicPublicationDirectory sourceParent,
        string sourceName,
        string sourcePath,
        AtomicPublicationDirectory targetParent,
        string targetName,
        string targetPath)
    {
        RequireSingleName(sourceName);
        RequireSingleName(targetName);
        return OperatingSystem.IsWindows()
            ? WindowsPathSecurity.MoveFileNoReplace(sourcePath, targetPath)
            : UnixPathSecurity.MoveFileNoReplace(
                sourceParent._handle,
                sourceName,
                targetParent._handle,
                targetName);
    }

    internal static void Exchange(
        AtomicPublicationDirectory firstParent,
        string firstName,
        string firstPath,
        AtomicPublicationDirectory secondParent,
        string secondName,
        string secondPath)
    {
        RequireSingleName(firstName);
        RequireSingleName(secondName);
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Windows atomic replacement must use the native replace operation");
        }

        UnixPathSecurity.Exchange(
            firstParent._handle,
            firstName,
            secondParent._handle,
            secondName);
    }

    internal QuarantinedEntry? QuarantineEntryNoReplace(
        string sourceName,
        string sourcePath,
        string quarantineName,
        string quarantinePath,
        AtomicPublicationDirectory? destinationParent = null)
    {
        var destination = destinationParent ?? this;
        RequireSingleName(sourceName);
        RequireSingleName(quarantineName);
        // macOS has no O_PATH equivalent: O_EVTONLY still rejects a valid 0200 file.
        // Its exact authority therefore starts at the parent-bound quarantine rename.
        SafeFileHandle? handle = OperatingSystem.IsWindows()
            ? WindowsPathSecurity.OpenEntryForRename(
                _handle,
                sourceName,
                sourcePath)
            : OperatingSystem.IsLinux()
                ? UnixPathSecurity.OpenEntryAt(
                    _handle,
                    sourceName,
                    sourcePath)
                : OperatingSystem.IsMacOS()
                    ? null
                    : throw new PlatformNotSupportedException(
                        "owner-only local paths require Linux, macOS, or Windows");
        try
        {
            var moved = OperatingSystem.IsWindows()
                ? WindowsPathSecurity.MoveEntryNoReplace(
                    handle ?? throw new InvalidOperationException(
                        "Windows quarantine requires an exact entry handle"),
                    destination._handle,
                    quarantineName)
                : UnixPathSecurity.MoveFileNoReplace(
                    _handle,
                    sourceName,
                    destination._handle,
                    quarantineName);
            if (!moved)
            {
                return null;
            }

            var quarantined = new QuarantinedEntry(
                destination,
                quarantineName,
                quarantinePath,
                handle);
            handle = null;
            return quarantined;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    public void Dispose() => _handle.Dispose();

    private static LocalEntry InspectHandle(SafeFileHandle handle)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.Inspect(handle)
            : UnixPathSecurity.Inspect(handle);

    private static void RequireSingleName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!string.Equals(name, System.IO.Path.GetFileName(name), StringComparison.Ordinal))
        {
            throw new ArgumentException("atomic publication entry name must not contain a directory", nameof(name));
        }
    }

    internal sealed class QuarantinedEntry : IDisposable
    {
        private AtomicPublicationDirectory _parent;
        private SafeFileHandle? _entryHandle;

        internal QuarantinedEntry(
            AtomicPublicationDirectory parent,
            string name,
            string path,
            SafeFileHandle? entryHandle)
        {
            _parent = parent;
            Name = name;
            Path = path;
            _entryHandle = entryHandle;
        }

        internal string Name { get; private set; }

        internal string Path { get; private set; }

        internal LocalEntry InspectName()
            => _parent.Inspect(Name);

        internal LocalEntry? InspectHandle()
            => _entryHandle is null
                ? null
                : AtomicPublicationDirectory.InspectHandle(_entryHandle);

        internal LocalEntry InspectBound()
        {
            var atName = InspectName();
            var opened = InspectHandle();
            if (opened is not null && !opened.SameObject(atName))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"quarantined local entry no longer matches its exact handle: {Path}");
            }

            return opened ?? atName;
        }

        internal bool RestoreNoReplace(string targetName, string targetPath, AtomicPublicationDirectory? destinationParent = null)
        {
            var destination = destinationParent ?? _parent;
            RequireSingleName(targetName);
            // No-replace protects a target winner. POSIX has no primitive that also
            // conditions the source rename on an expected inode; same-euid mutation
            // of the helper quarantine after target linearization is out of scope.
            var restored = OperatingSystem.IsWindows()
                ? WindowsPathSecurity.MoveEntryNoReplace(
                    _entryHandle
                        ?? throw new ObjectDisposedException(nameof(QuarantinedEntry)),
                    destination._handle,
                    targetName)
                : UnixPathSecurity.MoveFileNoReplace(
                    _parent._handle,
                    Name,
                    destination._handle,
                    targetName);
            if (restored)
            {
                _parent = destination;
                Name = targetName;
                Path = targetPath;
            }

            return restored;
        }

        internal void Delete(LocalEntryKind kind, LocalEntry expected)
        {
            var atName = InspectName();
            var opened = InspectHandle();
            if (!expected.SameObject(atName)
                || (opened is not null && !expected.SameObject(opened)))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local deletion quarantine changed before physical cleanup: {Path}");
            }

            if (OperatingSystem.IsWindows())
            {
                var handle = _entryHandle
                    ?? throw new ObjectDisposedException(nameof(QuarantinedEntry));
                WindowsPathSecurity.DeleteEntry(handle);
                handle.Dispose();
                _entryHandle = null;
                return;
            }

            // unlinkat binds the cleanup to the stable parent and random name, but
            // Linux/macOS cannot make it conditional on the expected inode. The
            // target path was already linearized by the quarantine rename.
            UnixPathSecurity.DeleteEntry(_parent._handle, Name, kind);
            _entryHandle?.Dispose();
            _entryHandle = null;
        }

        public void Dispose()
        {
            _entryHandle?.Dispose();
            _entryHandle = null;
        }
    }
}
