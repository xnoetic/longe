using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Longe.LocalStorage;

#pragma warning disable CA1416
internal static class UnixPathSecurity
{
    private const int LinuxCurrentWorkingDirectory = -100;
    // Linux ARM 的 fcntl ABI 与 x86 不同；错误的目录位会成为 O_DIRECT 并返回 EINVAL。
    private static int LinuxOpenDirectory => RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64
        ? 0x00004000 : 0x00010000;
    private static int LinuxOpenNoFollow => RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64
        ? 0x00008000 : 0x00020000;
    private const int LinuxOpenCloseOnExec = 0x00080000;
    private const int LinuxOpenCreate = 0x00000040;
    private const int LinuxOpenExclusive = 0x00000080;
    private const int LinuxOpenNonBlocking = 0x00000800;
    private const int LinuxOpenSynchronous = 0x00101000;
    private const int LinuxOpenPath = 0x00200000;
    private const nint LinuxFchmodAt2SystemCall = 452;
    private const int MacOpenNoFollow = 0x00000100;
    private const int MacOpenDirectory = 0x00100000;
    private const int MacOpenCloseOnExec = 0x01000000;
    private const int MacOpenCreate = 0x00000200;
    private const int MacOpenExclusive = 0x00000800;
    private const int MacOpenNonBlocking = 0x00000004;
    private const int MacOpenSynchronous = 0x00000080;
    private const int MacFileSecurityMode = 4;
    private const int MacFileSecurityAcl = 5;
    private const int MacAclTypeExtended = 0x00000100;
    private const int MacAclExtendedAllow = 1;
    private const ulong MacDirectoryAccessMask = (1UL << 1) | (1UL << 3);
    private const int OpenWriteOnly = 0x00000001;
    private const int OpenReadWrite = 0x00000002;
    private const int LockExclusive = 0x00000002;
    private const int LockNonBlocking = 0x00000004;
    private const int LockUnlock = 0x00000008;
    private const uint RenameNoReplace = 0x00000001;
    private const uint RenameExchange = 0x00000002;
    private const uint RenameSwap = 0x00000002;
    private const uint RenameExclusive = 0x00000004;
    private const int AtCurrentWorkingDirectory = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int MacAtSymlinkNoFollow = 0x0020;
    private const int AtEmptyPath = 0x1000;
    private const int LinuxAtRemoveDirectory = 0x200;
    private const int MacAtRemoveDirectory = 0x80;
    private const uint StatxBasicStats = 0x7ff;
    private const int ModeTypeMask = 0xF000;
    private const int RegularFileMode = 0x8000;
    private const int DirectoryMode = 0x4000;
    private const int SymlinkMode = 0xA000;

    /// <summary>进程级 UID 文本缓存（纯值映射，无跨插件可变状态）。</summary>
    private sealed record CachedOwnerString(uint Uid, string Text);
    private static volatile CachedOwnerString? s_cachedOwner;

    internal static string CurrentOwner => FormatOwner(GetEffectiveUserId());

    private static string FormatOwner(uint uid)
    {
        if (uid == 0)
        {
            return "0";
        }

        var cached = s_cachedOwner;
        if (cached is not null && cached.Uid == uid)
        {
            return cached.Text;
        }

        var text = uid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        s_cachedOwner = new CachedOwnerString(uid, text);
        return text;
    }

    internal static void RequireStableDirectoryAuthority(LocalEntry entry, string path)
    {
        if (!string.Equals(entry.Owner, "0", StringComparison.Ordinal)
            && !string.Equals(entry.Owner, CurrentOwner, StringComparison.Ordinal))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.WrongOwner,
                $"local directory chain crosses an untrusted owner boundary: {path}");
        }

        var mode = entry.UnixMode
            ?? throw new IOException($"local directory has no Unix mode metadata: {path}");
        const UnixFileMode sharedWrite = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        if ((mode & sharedWrite) != 0 && (mode & UnixFileMode.StickyBit) == 0)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"local directory chain contains a shared-writable non-sticky boundary: {path}");
        }
    }

    internal static LocalEntry Inspect(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("owner-only local paths require Linux, macOS, or Windows");
        }

        Span<byte> buffer = stackalloc byte[512];
        ref var bufferRef = ref MemoryMarshal.GetReference(buffer);
        int result;
        ushort mode;
        uint owner;
        ulong inode;
        ulong device;
        if (OperatingSystem.IsLinux())
        {
            result = StatX(AtCurrentWorkingDirectory, path, AtSymlinkNoFollow, StatxBasicStats, ref bufferRef);
            if (result != 0)
            {
                return MissingOrThrow(path);
            }

            owner = MemoryMarshal.Read<uint>(buffer.Slice(20, 4));
            mode = MemoryMarshal.Read<ushort>(buffer.Slice(28, 2));
            inode = MemoryMarshal.Read<ulong>(buffer.Slice(32, 8));
            var major = MemoryMarshal.Read<uint>(buffer.Slice(136, 4));
            var minor = MemoryMarshal.Read<uint>(buffer.Slice(140, 4));
            device = ((ulong)major << 32) | minor;
        }
        else
        {
            result = LStat(path, ref bufferRef);
            if (result != 0)
            {
                return MissingOrThrow(path);
            }

            device = MemoryMarshal.Read<uint>(buffer.Slice(0, 4));
            mode = MemoryMarshal.Read<ushort>(buffer.Slice(4, 2));
            inode = MemoryMarshal.Read<ulong>(buffer.Slice(8, 8));
            owner = MemoryMarshal.Read<uint>(buffer.Slice(16, 4));
        }

        var kind = (mode & ModeTypeMask) switch
        {
            RegularFileMode => LocalEntryKind.RegularFile,
            DirectoryMode => LocalEntryKind.Directory,
            SymlinkMode => LocalEntryKind.ReparsePoint,
            _ => LocalEntryKind.Other,
        };
        var permissions = (UnixFileMode)(mode & 0x0fff);
        return new LocalEntry(
            kind,
            $"{device:x16}:{inode:x16}",
            FormatOwner(owner),
            permissions,
            null);
    }

    internal static void Tighten(FileStream stream, LocalEntryKind kind)
        => Tighten(stream.SafeFileHandle, kind);

    internal static void Tighten(SafeFileHandle handle, LocalEntryKind kind)
        => ApplyPermissions(
            handle,
            kind == LocalEntryKind.Directory
                ? OwnerOnlyPath.PrivateDirectoryMode
                : OwnerOnlyPath.PrivateFileMode);

    internal static void ApplyPermissions(SafeFileHandle handle, UnixFileMode mode)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            var descriptor = handle.DangerousGetHandle().ToInt32();
            if (ChangeMode(descriptor, (uint)mode) != 0)
            {
                throw new IOException(
                    "failed to tighten an opened local file handle",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    internal static void Sync(SafeFileHandle handle)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            var descriptor = handle.DangerousGetHandle().ToInt32();
            if (SyncFile(descriptor) != 0)
            {
                throw new IOException(
                    "failed to synchronize an opened local directory",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    internal static SafeFileHandle OpenDirectory(string path)
    {
        var flags = OperatingSystem.IsLinux()
            ? LinuxOpenDirectory | LinuxOpenNoFollow | LinuxOpenCloseOnExec
            : MacOpenDirectory | MacOpenNoFollow | MacOpenCloseOnExec;
        return OpenDirectoryWithFlags(path, flags);
    }

    internal static bool CreateDirectory(string path)
    {
        if (OperatingSystem.IsMacOS())
        {
            return CreateMacDirectoryWithTemporaryAcl(path);
        }

        if (MakeDirectory(path, (uint)OwnerOnlyPath.PrivateDirectoryMode) == 0)
        {
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        if (error == 17)
        {
            return false;
        }

        throw new IOException(
            $"failed to create owner-only local directory: {path}",
            new Win32Exception(error));
    }

    internal static SafeFileHandle OpenDirectoryFollowingLinks(string path)
    {
        // 仅供已验证 parent authority 的创建归一使用：/tmp 这类 root-owned 系统 symlink
        // 已被 owner-controlled chain 复核批准，handle 只用于相对 fchmodat，
        // 归一后调用方立刻重新核对 parent identity，任何 swap 都会 fail closed。
        var flags = OperatingSystem.IsLinux()
            ? LinuxOpenDirectory | LinuxOpenCloseOnExec
            : MacOpenDirectory | MacOpenCloseOnExec;
        return OpenDirectoryWithFlags(path, flags);
    }

    private static SafeFileHandle OpenDirectoryWithFlags(string path, int flags)
    {
        var descriptor = Open(path, flags);
        if (descriptor >= 0)
        {
            return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        }

        var error = Marshal.GetLastPInvokeError();
        throw new IOException(
            $"failed to open local directory without following links: {path}",
            new Win32Exception(error));
    }

    private static long StatxNanoseconds(ReadOnlySpan<byte> timestamp)
        => checked(MemoryMarshal.Read<long>(timestamp.Slice(0, 8)) * 1_000_000_000L
            + MemoryMarshal.Read<uint>(timestamp.Slice(8, 4)));

    internal static LocalEntry Inspect(SafeFileHandle handle)
    {
        Span<byte> buffer = stackalloc byte[512];
        ref var bufferRef = ref MemoryMarshal.GetReference(buffer);
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            var descriptor = handle.DangerousGetHandle().ToInt32();
            ushort mode;
            uint owner;
            ulong inode;
            ulong device;
            if (OperatingSystem.IsLinux())
            {
                if (StatX(descriptor, "", AtEmptyPath, StatxBasicStats, ref bufferRef) != 0)
                {
                    throw new IOException(
                        "failed to inspect an opened local file handle",
                        new Win32Exception(Marshal.GetLastPInvokeError()));
                }

                owner = MemoryMarshal.Read<uint>(buffer.Slice(20, 4));
                mode = MemoryMarshal.Read<ushort>(buffer.Slice(28, 2));
                inode = MemoryMarshal.Read<ulong>(buffer.Slice(32, 8));
                var major = MemoryMarshal.Read<uint>(buffer.Slice(136, 4));
                var minor = MemoryMarshal.Read<uint>(buffer.Slice(140, 4));
                device = ((ulong)major << 32) | minor;
            }
            else
            {
                if (FStat(descriptor, ref bufferRef) != 0)
                {
                    throw new IOException(
                        "failed to inspect an opened local file handle",
                        new Win32Exception(Marshal.GetLastPInvokeError()));
                }

                device = MemoryMarshal.Read<uint>(buffer.Slice(0, 4));
                mode = MemoryMarshal.Read<ushort>(buffer.Slice(4, 2));
                inode = MemoryMarshal.Read<ulong>(buffer.Slice(8, 8));
                owner = MemoryMarshal.Read<uint>(buffer.Slice(16, 4));
            }

            var kind = (mode & ModeTypeMask) switch
            {
                RegularFileMode => LocalEntryKind.RegularFile,
                DirectoryMode => LocalEntryKind.Directory,
                SymlinkMode => LocalEntryKind.ReparsePoint,
                _ => LocalEntryKind.Other,
            };
            return new LocalEntry(
                kind,
                $"{device:x16}:{inode:x16}",
                FormatOwner(owner),
                (UnixFileMode)(mode & 0x0fff),
                null);
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    internal static LocalEntry InspectAt(SafeFileHandle parentHandle, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Span<byte> buffer = stackalloc byte[512];
        ref var bufferRef = ref MemoryMarshal.GetReference(buffer);
        var added = false;
        try
        {
            parentHandle.DangerousAddRef(ref added);
            var descriptor = parentHandle.DangerousGetHandle().ToInt32();
            int result;
            ushort mode;
            uint owner;
            ulong inode;
            ulong device;
            if (OperatingSystem.IsLinux())
            {
                result = StatX(descriptor, name, AtSymlinkNoFollow, StatxBasicStats, ref bufferRef);
                if (result != 0)
                {
                    return MissingAtOrThrow(name);
                }

                owner = MemoryMarshal.Read<uint>(buffer.Slice(20, 4));
                mode = MemoryMarshal.Read<ushort>(buffer.Slice(28, 2));
                inode = MemoryMarshal.Read<ulong>(buffer.Slice(32, 8));
                var major = MemoryMarshal.Read<uint>(buffer.Slice(136, 4));
                var minor = MemoryMarshal.Read<uint>(buffer.Slice(140, 4));
                device = ((ulong)major << 32) | minor;
            }
            else if (OperatingSystem.IsMacOS())
            {
                result = FStatAt(descriptor, name, ref bufferRef, MacAtSymlinkNoFollow);
                if (result != 0)
                {
                    return MissingAtOrThrow(name);
                }

                device = MemoryMarshal.Read<uint>(buffer.Slice(0, 4));
                mode = MemoryMarshal.Read<ushort>(buffer.Slice(4, 2));
                inode = MemoryMarshal.Read<ulong>(buffer.Slice(8, 8));
                owner = MemoryMarshal.Read<uint>(buffer.Slice(16, 4));
            }
            else
            {
                throw new PlatformNotSupportedException("owner-only local paths require Linux, macOS, or Windows");
            }

            var kind = (mode & ModeTypeMask) switch
            {
                RegularFileMode => LocalEntryKind.RegularFile,
                DirectoryMode => LocalEntryKind.Directory,
                SymlinkMode => LocalEntryKind.ReparsePoint,
                _ => LocalEntryKind.Other,
            };
            return new LocalEntry(
                kind,
                $"{device:x16}:{inode:x16}",
                FormatOwner(owner),
                (UnixFileMode)(mode & 0x0fff),
                null);
        }
        finally
        {
            if (added)
            {
                parentHandle.DangerousRelease();
            }
        }
    }

    internal static LocalFileContentVersion CaptureContentVersion(SafeFileHandle handle)
    {
        Span<byte> buffer = stackalloc byte[512];
        ref var bufferRef = ref MemoryMarshal.GetReference(buffer);
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            var descriptor = handle.DangerousGetHandle().ToInt32();
            ulong inode;
            ulong device;
            long length;
            long lastWrite;
            long change;
            if (OperatingSystem.IsLinux())
            {
                if (StatX(descriptor, "", AtEmptyPath, StatxBasicStats, ref bufferRef) != 0)
                {
                    throw new IOException(
                        "failed to inspect an opened local file handle",
                        new Win32Exception(Marshal.GetLastPInvokeError()));
                }

                inode = MemoryMarshal.Read<ulong>(buffer.Slice(32, 8));
                length = MemoryMarshal.Read<long>(buffer.Slice(40, 8));
                change = StatxNanoseconds(buffer.Slice(96, 12));
                lastWrite = StatxNanoseconds(buffer.Slice(112, 12));
                var major = MemoryMarshal.Read<uint>(buffer.Slice(136, 4));
                var minor = MemoryMarshal.Read<uint>(buffer.Slice(140, 4));
                device = ((ulong)major << 32) | minor;
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (FStat(descriptor, ref bufferRef) != 0)
                {
                    throw new IOException(
                        "failed to inspect an opened local file handle",
                        new Win32Exception(Marshal.GetLastPInvokeError()));
                }

                device = MemoryMarshal.Read<uint>(buffer.Slice(0, 4));
                inode = MemoryMarshal.Read<ulong>(buffer.Slice(8, 8));
                lastWrite = TimespecNanoseconds(buffer.Slice(48, 16));
                change = TimespecNanoseconds(buffer.Slice(64, 16));
                length = MemoryMarshal.Read<long>(buffer.Slice(96, 8));
            }
            else
            {
                throw new PlatformNotSupportedException("owner-only local paths require Linux, macOS, or Windows");
            }

            return new LocalFileContentVersion($"{device:x16}:{inode:x16}", length, lastWrite, change);
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    private static long TimespecNanoseconds(ReadOnlySpan<byte> timespec)
        => checked((MemoryMarshal.Read<long>(timespec[..8]) * 1_000_000_000L)
            + MemoryMarshal.Read<long>(timespec.Slice(8, 8)));

    internal static string Identity(SafeFileHandle handle) => Inspect(handle).Identity;

    internal static string ResolveLinkTarget(string path)
    {
        for (var capacity = 256; capacity <= 65536; capacity *= 2)
        {
            var buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                var length = ReadLink(path, buffer, (nuint)capacity);
                if (length < 0)
                {
                    throw new IOException(
                        $"failed to read a trusted local symlink target: {path}",
                        new Win32Exception(Marshal.GetLastPInvokeError()));
                }

                var count = checked((int)length);
                if (count < capacity)
                {
                    return Marshal.PtrToStringUTF8(buffer, count)
                        ?? throw new IOException($"trusted local symlink target is not valid UTF-8: {path}");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        throw new IOException($"trusted local symlink target exceeds the supported path length: {path}");
    }

    /// <summary>libc <c>realpath(3)</c>：路径缺席（ENOENT）返回 false，其余失败按类别抛出。</summary>
    internal static bool TryResolveRealPath(string path, out string resolved)
    {
        // macOS 显式绑定 `realpath$DARWIN_EXTSN`：现代 SDK 编译的 C 代码（含 libuv 的
        // realpath.native）在 x64 与 arm64 上链接的都是它；裸 `realpath` 在 x64 上是旧兼容变体。
        var buffer = OperatingSystem.IsMacOS()
            ? RealPathDarwin(path, IntPtr.Zero)
            : RealPath(path, IntPtr.Zero);
        if (buffer == IntPtr.Zero)
        {
            var error = Marshal.GetLastPInvokeError();
            var inner = new Win32Exception(error);
            resolved = string.Empty;
            return error switch
            {
                2 => false,
                20 => throw new DirectoryNotFoundException(
                    $"cannot resolve \"{path}\": a parent path segment is not a directory", inner),
                1 or 13 => throw new UnauthorizedAccessException(
                    $"cannot resolve \"{path}\": {inner.Message}", inner),
                _ => throw new IOException($"cannot resolve \"{path}\": {inner.Message}", inner),
            };
        }

        try
        {
            resolved = Marshal.PtrToStringUTF8(buffer)
                ?? throw new IOException($"realpath returned no path: {path}");
            return true;
        }
        finally
        {
            Free(buffer);
        }
    }

    internal static FileStream OpenFile(
        string path,
        FileMode mode,
        FileAccess access,
        FileShare share,
        FileOptions options,
        bool requireCurrentOwner = true)
    {
        if (!requireCurrentOwner && (mode != FileMode.Open || access != FileAccess.Read))
        {
            throw new ArgumentException("owner-neutral opening is read-only");
        }

        if (mode is not FileMode.Open and not FileMode.CreateNew)
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "secure Unix open accepts only Open or CreateNew");
        }

        const FileOptions supportedOptions = FileOptions.Asynchronous
            | FileOptions.RandomAccess
            | FileOptions.SequentialScan
            | FileOptions.WriteThrough;
        if ((options & ~supportedOptions) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options, "unsupported secure Unix file option");
        }

        var flags = access switch
        {
            FileAccess.Read => 0,
            FileAccess.Write => OpenWriteOnly,
            FileAccess.ReadWrite => OpenReadWrite,
            _ => throw new ArgumentOutOfRangeException(nameof(access)),
        };
        flags |= OperatingSystem.IsLinux()
            ? LinuxOpenNoFollow | LinuxOpenCloseOnExec | LinuxOpenNonBlocking
            : MacOpenNoFollow | MacOpenCloseOnExec | MacOpenNonBlocking;
        if ((options & FileOptions.WriteThrough) != 0)
        {
            flags |= OperatingSystem.IsLinux() ? LinuxOpenSynchronous : MacOpenSynchronous;
        }

        var descriptor = mode == FileMode.CreateNew
            ? OperatingSystem.IsMacOS()
                ? OpenMacFileWithMode(path, flags | MacOpenCreate | MacOpenExclusive)
                : OpenWithMode(path, flags | LinuxOpenCreate | LinuxOpenExclusive,
                    (uint)OwnerOnlyPath.PrivateFileMode)
            : Open(path, flags);
        if (descriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw requireCurrentOwner ? MapOpenFailure(path, error) : MapRegularReadFailure(path, error);
        }

        var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        var locked = false;
        try
        {
            var opened = Inspect(handle);
            PathSecurity.Require(opened, LocalEntryKind.RegularFile, path, requireCurrentOwner);
            if (mode == FileMode.CreateNew && opened.UnixMode != OwnerOnlyPath.PrivateFileMode)
            {
                // POSIX create mode 会被进程 umask 掩码；与目录创建同一纪律，在 exact handle 上立即归一。
                ApplyPermissions(handle, OwnerOnlyPath.PrivateFileMode);
                var normalized = Inspect(handle);
                PathSecurity.Require(normalized, LocalEntryKind.RegularFile, path, requireCurrentOwner);
                if (!opened.SameObject(normalized)
                    || normalized.UnixMode != OwnerOnlyPath.PrivateFileMode)
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"newly created local file changed while its exact handle mode was normalized: {path}");
                }
            }
            if (share == FileShare.None)
            {
                if (LockFile(descriptor, LockExclusive | LockNonBlocking) != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    var inner = new Win32Exception(error);
                    if (error is 11 or 35)
                    {
                        throw new LocalPathLeaseException(
                            $"exclusive local file lease is already held: {path}",
                            inner);
                    }

                    throw new IOException(
                        $"failed to acquire an exclusive local file lease: {path}",
                        inner);
                }

                locked = true;
            }

            return new PathBoundFileStream(
                handle,
                path,
                access,
                isAsync: false,
                locked ? ReleaseExclusiveLock : null);
        }
        catch
        {
            if (locked)
            {
                ReleaseExclusiveLock(handle);
            }

            handle.Dispose();
            throw;
        }
    }

    // flock 锁属于 open file description（OFD）而非 descriptor：并发线程 fork 出的子进程在
    // exec 关闭 O_CLOEXEC descriptor 之前持有同一 OFD 的副本，只 close 本进程的 descriptor
    // 不会释放锁，下一次 LOCK_EX|LOCK_NB 会撞上已经释放的旧租约（Linux vfork 与 macOS fork
    // 同理）。LOCK_UN 作用于 OFD 本身，于是锁的寿命止于本进程释放该流，与仍存活的副本无关；
    // .NET 自己打开的 FileShare.None 流在 SafeFileHandle.ReleaseHandle 里做同样的事，
    // 这里的 descriptor 由 Longe 自行打开，必须自己补上。解锁失败只会退回"close 时才释放"
    // 的旧语义，后续获取仍按 lease contention fail closed，所以与 .NET 一样忽略返回值。
    private static void ReleaseExclusiveLock(SafeFileHandle handle)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            _ = LockFile(handle.DangerousGetHandle().ToInt32(), LockUnlock);
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    private static int OpenMacFileWithMode(string path, int flags)
    {
        // Darwin ARM64 的变参通过栈传递；固定签名 P/Invoke 不能把 open 的 mode
        // 作为第三个寄存器参数。openx_np 使用固定签名的 filesec_t，保留相同 flags。
        var security = FileSecurityInit();
        if (security == 0)
            throw NativeFailure("failed to allocate macOS file creation security", path);
        nint mode = 0;
        try
        {
            mode = Marshal.AllocHGlobal(sizeof(short));
            Marshal.WriteInt16(mode, unchecked((short)(ushort)OwnerOnlyPath.PrivateFileMode));
            if (FileSecuritySetProperty(security, MacFileSecurityMode, mode) != 0)
                throw NativeFailure("failed to set the macOS file creation mode", path);
            var descriptor = OpenWithSecurity(path, flags, security);
            if (descriptor < 0)
                throw MapOpenFailure(path, Marshal.GetLastPInvokeError());
            return descriptor;
        }
        finally
        {
            if (mode != 0) Marshal.FreeHGlobal(mode);
            FileSecurityFree(security);
        }
    }

    internal static LocalEntry NormalizeCreatedDirectoryMode(
        string path,
        LocalEntry created,
        LocalEntry expectedParent,
        bool createdByHelper,
        bool forceLinuxProcFdChmodFallback)
    {
        // POSIX mkdir 的创建 mode 会被进程 umask 掩码；这里在刚创建的 exact entry 上归一。
        // Linux 在 O_PATH exact child handle 上发起 fchmodat2(AT_EMPTY_PATH)；macOS 创建时
        // 带仅限当前 owner 的临时 ACL，再通过 no-follow exact child handle fchmod 并移除 ACL。
        var parent = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw new IOException($"created local directory has no parent directory: {path}");
        using var parentHandle = OpenDirectoryFollowingLinks(parent);
        var parentEntry = Inspect(parentHandle);
        // parent authority 已由调用方的 owner-controlled chain 复核建立；root-owned 系统目录同样合法。
        PathSecurity.Require(parentEntry, LocalEntryKind.Directory, parent, requireCurrentOwner: false);
        RequireStableDirectoryAuthority(parentEntry, parent);
        if (expectedParent.Kind == LocalEntryKind.Directory
            && !expectedParent.SameObject(parentEntry))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"newly created local directory parent changed before its creation mode was normalized: {parent}");
        }

        var fileName = Path.GetFileName(path);
        if (OperatingSystem.IsLinux())
        {
            using var identityHandle = OpenDirectoryAt(
                parentHandle,
                fileName,
                path,
                usePathHandle: true);
            var identityEntry = Inspect(identityHandle);
            PathSecurity.Require(identityEntry, LocalEntryKind.Directory, path);
            if (!created.SameObject(identityEntry))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"newly created local directory changed before its creation mode was normalized: {path}");
            }

            if (!PathSecurity.IsPrivate(identityEntry))
            {
                NormalizeLinuxDirectoryHandle(
                    identityHandle,
                    path,
                    forceLinuxProcFdChmodFallback);
            }

            var normalizedIdentity = Inspect(identityHandle);
            PathSecurity.Require(normalizedIdentity, LocalEntryKind.Directory, path);
            if (!identityEntry.SameObject(normalizedIdentity)
                || !PathSecurity.IsPrivate(normalizedIdentity))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"newly created local directory changed while its exact handle mode was normalized: {path}");
            }
        }

        using var directoryHandle = OpenDirectoryAt(
            parentHandle,
            fileName,
            path,
            usePathHandle: false);
        var opened = Inspect(directoryHandle);
        PathSecurity.Require(opened, LocalEntryKind.Directory, path);
        if (!created.SameObject(opened))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"newly created local directory changed before its creation mode was normalized: {path}");
        }

        ApplyPermissions(directoryHandle, OwnerOnlyPath.PrivateDirectoryMode);
        if (OperatingSystem.IsMacOS() && createdByHelper)
        {
            RemoveMacTemporaryAcl(directoryHandle, path);
        }

        var normalizedHandle = Inspect(directoryHandle);
        PathSecurity.Require(normalizedHandle, LocalEntryKind.Directory, path);
        if (!opened.SameObject(normalizedHandle)
            || !PathSecurity.IsPrivate(normalizedHandle))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"newly created local directory changed while its handle-bound mode was normalized: {path}");
        }

        var normalizedPath = PathSecurity.Inspect(path);
        PathSecurity.Require(normalizedPath, LocalEntryKind.Directory, path);
        if (!normalizedHandle.SameObject(normalizedPath))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"newly created local directory changed while its creation mode was normalized: {path}");
        }

        var parentAfter = Inspect(parentHandle);
        PathSecurity.Require(parentAfter, LocalEntryKind.Directory, parent, requireCurrentOwner: false);
        RequireStableDirectoryAuthority(parentAfter, parent);
        if (!parentEntry.SameObject(parentAfter))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"newly created local directory parent changed while its mode was normalized: {parent}");
        }

        PathSecurity.RequireOwnerControlledDirectoryChain(parent);

        return normalizedPath;
    }

    private static void NormalizeLinuxDirectoryHandle(
        SafeFileHandle directoryHandle,
        string path,
        bool forceProcFdFallback)
    {
        var added = false;
        try
        {
            directoryHandle.DangerousAddRef(ref added);
            var descriptor = directoryHandle.DangerousGetHandle().ToInt32();
            if (!forceProcFdFallback
                && SyscallFchmodAt2(
                    LinuxFchmodAt2SystemCall,
                    descriptor,
                    string.Empty,
                    (uint)OwnerOnlyPath.PrivateDirectoryMode,
                    AtEmptyPath) == 0)
            {
                return;
            }

            var error = forceProcFdFallback ? 38 : Marshal.GetLastPInvokeError();
            if (error is not 22 and not 38)
            {
                throw new IOException(
                    $"failed to normalize the creation mode of an exact new local directory handle: {path}",
                    new Win32Exception(error));
            }

            // Older Linux kernels lack fchmodat2(AT_EMPTY_PATH). /proc/self/fd/N is a
            // kernel-owned magic link to this still-addref'd O_PATH descriptor, so chmod
            // remains bound to the exact inode and never resolves the attacker-controlled path.
            const string procFdParent = "/proc/self/fd";
            PathSecurity.RequireOwnerControlledDirectoryChain(procFdParent);
            var descriptorPath = $"{procFdParent}/{descriptor}";
            if (ChangeModePath(
                descriptorPath,
                (uint)OwnerOnlyPath.PrivateDirectoryMode) != 0)
            {
                throw new IOException(
                    $"failed to normalize the exact new local directory through its procfs descriptor: {path}",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }

            PathSecurity.RequireOwnerControlledDirectoryChain(procFdParent);
        }
        finally
        {
            if (added)
            {
                directoryHandle.DangerousRelease();
            }
        }
    }

    private static bool CreateMacDirectoryWithTemporaryAcl(string path)
    {
        nint acl = 0;
        nint fileSecurity = 0;
        var aclHolder = Marshal.AllocHGlobal(IntPtr.Size);
        var entryHolder = Marshal.AllocHGlobal(IntPtr.Size);
        var uuid = Marshal.AllocHGlobal(16);
        var mode = Marshal.AllocHGlobal(sizeof(ushort));
        try
        {
            acl = AclInit(1);
            if (acl == 0)
            {
                throw NativeFailure("failed to allocate the temporary macOS directory ACL", path);
            }

            Marshal.WriteIntPtr(aclHolder, acl);
            if (AclCreateEntry(aclHolder, entryHolder) != 0)
            {
                throw NativeFailure("failed to create the temporary macOS directory ACL entry", path);
            }

            acl = Marshal.ReadIntPtr(aclHolder);
            var entry = Marshal.ReadIntPtr(entryHolder);
            if (MapUserIdToUuid(GetEffectiveUserId(), uuid) != 0
                || AclSetTagType(entry, MacAclExtendedAllow) != 0
                || AclSetQualifier(entry, uuid) != 0
                || AclSetPermissionMask(entry, MacDirectoryAccessMask) != 0)
            {
                throw NativeFailure("failed to authorize the exact macOS directory owner", path);
            }

            fileSecurity = FileSecurityInit();
            if (fileSecurity == 0)
            {
                throw NativeFailure("failed to allocate macOS directory creation security", path);
            }

            Marshal.WriteInt16(mode, unchecked((short)(ushort)OwnerOnlyPath.PrivateDirectoryMode));
            if (FileSecuritySetProperty(fileSecurity, MacFileSecurityMode, mode) != 0)
            {
                throw NativeFailure("failed to set the macOS directory creation mode", path);
            }

            Marshal.WriteIntPtr(aclHolder, acl);
            if (FileSecuritySetProperty(fileSecurity, MacFileSecurityAcl, aclHolder) != 0)
            {
                throw NativeFailure("failed to set the temporary macOS directory ACL", path);
            }

            if (MakeDirectoryWithSecurity(path, fileSecurity) == 0)
            {
                return true;
            }

            var error = Marshal.GetLastPInvokeError();
            if (error == 17)
            {
                return false;
            }

            throw new IOException(
                $"failed to create owner-only macOS local directory: {path}",
                new Win32Exception(error));
        }
        finally
        {
            if (fileSecurity != 0)
            {
                FileSecurityFree(fileSecurity);
            }

            if (acl != 0)
            {
                _ = AclFree(acl);
            }

            Marshal.FreeHGlobal(mode);
            Marshal.FreeHGlobal(uuid);
            Marshal.FreeHGlobal(entryHolder);
            Marshal.FreeHGlobal(aclHolder);
        }
    }

    private static void RemoveMacTemporaryAcl(SafeFileHandle directoryHandle, string path)
    {
        var acl = AclInit(0);
        if (acl == 0)
        {
            throw NativeFailure("failed to allocate an empty macOS directory ACL", path);
        }

        var added = false;
        try
        {
            directoryHandle.DangerousAddRef(ref added);
            if (AclSetFileDescriptor(
                directoryHandle.DangerousGetHandle().ToInt32(),
                acl,
                MacAclTypeExtended) != 0)
            {
                throw NativeFailure("failed to remove the temporary macOS directory ACL", path);
            }
        }
        finally
        {
            if (added)
            {
                directoryHandle.DangerousRelease();
            }

            _ = AclFree(acl);
        }
    }

    private static IOException NativeFailure(string message, string path)
        => new(
            $"{message}: {path}",
            new Win32Exception(Marshal.GetLastPInvokeError()));

    internal static SafeFileHandle OpenDirectoryAt(
        SafeFileHandle parentHandle,
        string fileName,
        string path,
        bool usePathHandle = false)
    {
        var added = false;
        try
        {
            parentHandle.DangerousAddRef(ref added);
            var flags = OperatingSystem.IsLinux()
                ? LinuxOpenDirectory | LinuxOpenNoFollow | LinuxOpenCloseOnExec
                    | (usePathHandle ? LinuxOpenPath : 0)
                : MacOpenDirectory | MacOpenNoFollow | MacOpenCloseOnExec;
            var descriptor = OpenAt(
                parentHandle.DangerousGetHandle().ToInt32(),
                fileName,
                flags);
            if (descriptor >= 0)
            {
                return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
            }

            throw new IOException(
                $"failed to open a newly created local directory without following links: {path}",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        finally
        {
            if (added)
            {
                parentHandle.DangerousRelease();
            }
        }
    }

    internal static SafeFileHandle OpenFileAt(
        SafeFileHandle parentHandle,
        string fileName,
        string path)
    {
        var added = false;
        try
        {
            parentHandle.DangerousAddRef(ref added);
            var flags = OperatingSystem.IsLinux()
                ? LinuxOpenNoFollow | LinuxOpenCloseOnExec | LinuxOpenNonBlocking
                : MacOpenNoFollow | MacOpenCloseOnExec | MacOpenNonBlocking;
            var descriptor = OpenAt(
                parentHandle.DangerousGetHandle().ToInt32(),
                fileName,
                flags);
            if (descriptor >= 0)
            {
                return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
            }

            throw MapOpenFailure(path, Marshal.GetLastPInvokeError());
        }
        finally
        {
            if (added)
            {
                parentHandle.DangerousRelease();
            }
        }
    }

    internal static SafeFileHandle OpenEntryAt(
        SafeFileHandle parentHandle,
        string fileName,
        string path)
    {
        var added = false;
        try
        {
            parentHandle.DangerousAddRef(ref added);
            if (!OperatingSystem.IsLinux())
            {
                throw new PlatformNotSupportedException(
                    "exact entry handles for quarantine require Linux or Windows");
            }

            var flags = LinuxOpenPath | LinuxOpenNoFollow | LinuxOpenCloseOnExec;
            var descriptor = OpenAt(
                parentHandle.DangerousGetHandle().ToInt32(),
                fileName,
                flags);
            if (descriptor >= 0)
            {
                return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
            }

            throw new IOException(
                $"failed to open an exact parent-bound local entry for quarantine: {path}",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        finally
        {
            if (added)
            {
                parentHandle.DangerousRelease();
            }
        }
    }

    internal static void Exchange(string first, string second)
    {
        int result;
        if (OperatingSystem.IsLinux())
        {
            result = RenameAt2(
                LinuxCurrentWorkingDirectory,
                first,
                LinuxCurrentWorkingDirectory,
                second,
                RenameExchange);
        }
        else if (OperatingSystem.IsMacOS())
        {
            result = RenameX(first, second, RenameSwap);
        }
        else
        {
            throw new PlatformNotSupportedException(
                "atomic local-file exchange is supported only on Linux, macOS, and Windows");
        }

        if (result != 0)
        {
            throw new IOException(
                $"failed to atomically exchange local path entries: {first}, {second}",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    internal static void Exchange(
        SafeFileHandle firstParent,
        string firstName,
        SafeFileHandle secondParent,
        string secondName)
    {
        var firstAdded = false;
        var secondAdded = false;
        try
        {
            firstParent.DangerousAddRef(ref firstAdded);
            secondParent.DangerousAddRef(ref secondAdded);
            var firstDescriptor = firstParent.DangerousGetHandle().ToInt32();
            var secondDescriptor = secondParent.DangerousGetHandle().ToInt32();
            var result = OperatingSystem.IsLinux()
                ? RenameAt2(firstDescriptor, firstName, secondDescriptor, secondName, RenameExchange)
                : OperatingSystem.IsMacOS()
                    ? RenameAtX(firstDescriptor, firstName, secondDescriptor, secondName, RenameSwap)
                    : throw new PlatformNotSupportedException(
                        "atomic local-file exchange is supported only on Linux, macOS, and Windows");
            if (result != 0)
            {
                throw new IOException(
                    $"failed to atomically exchange parent-bound local entries: {firstName}, {secondName}",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }
        }
        finally
        {
            if (secondAdded)
            {
                secondParent.DangerousRelease();
            }

            if (firstAdded)
            {
                firstParent.DangerousRelease();
            }
        }
    }

    internal static bool MoveFileNoReplace(string source, string target)
    {
        int result;
        if (OperatingSystem.IsLinux())
        {
            result = RenameAt2(
                LinuxCurrentWorkingDirectory,
                source,
                LinuxCurrentWorkingDirectory,
                target,
                RenameNoReplace);
        }
        else if (OperatingSystem.IsMacOS())
        {
            result = RenameX(source, target, RenameExclusive);
        }
        else
        {
            throw new PlatformNotSupportedException(
                "atomic no-replace publication is supported only on Linux, macOS, and Windows");
        }

        if (result == 0)
        {
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        if (error == 17)
        {
            return false;
        }

        throw new IOException(
            $"failed to atomically publish a new local file without replacement: {source}, {target}",
            new Win32Exception(error));
    }

    internal static bool MoveFileNoReplace(
        SafeFileHandle sourceParent,
        string sourceName,
        SafeFileHandle targetParent,
        string targetName)
    {
        var sourceAdded = false;
        var targetAdded = false;
        try
        {
            sourceParent.DangerousAddRef(ref sourceAdded);
            targetParent.DangerousAddRef(ref targetAdded);
            var sourceDescriptor = sourceParent.DangerousGetHandle().ToInt32();
            var targetDescriptor = targetParent.DangerousGetHandle().ToInt32();
            var result = OperatingSystem.IsLinux()
                ? RenameAt2(sourceDescriptor, sourceName, targetDescriptor, targetName, RenameNoReplace)
                : OperatingSystem.IsMacOS()
                    ? RenameAtX(sourceDescriptor, sourceName, targetDescriptor, targetName, RenameExclusive)
                    : throw new PlatformNotSupportedException(
                        "atomic no-replace publication is supported only on Linux, macOS, and Windows");
            if (result == 0)
            {
                return true;
            }

            var error = Marshal.GetLastPInvokeError();
            if (error == 17)
            {
                return false;
            }

            throw new IOException(
                $"failed to atomically publish parent-bound local entries without replacement: {sourceName}, {targetName}",
                new Win32Exception(error));
        }
        finally
        {
            if (targetAdded)
            {
                targetParent.DangerousRelease();
            }

            if (sourceAdded)
            {
                sourceParent.DangerousRelease();
            }
        }
    }

    internal static void DeleteEntry(
        SafeFileHandle parent,
        string name,
        LocalEntryKind kind)
    {
        var added = false;
        try
        {
            parent.DangerousAddRef(ref added);
            var flags = kind == LocalEntryKind.Directory
                ? OperatingSystem.IsLinux() ? LinuxAtRemoveDirectory : MacAtRemoveDirectory
                : 0;
            if (UnlinkAt(parent.DangerousGetHandle().ToInt32(), name, flags) != 0)
            {
                throw new IOException(
                    $"failed to delete a quarantined parent-bound local entry: {name}",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }
        }
        finally
        {
            if (added)
            {
                parent.DangerousRelease();
            }
        }
    }

    private static LocalEntry MissingAtOrThrow(string name)
    {
        var error = Marshal.GetLastPInvokeError();
        if (error is 2 or 20)
        {
            return LocalEntry.Missing;
        }

        throw new IOException(
            $"failed to inspect parent-bound local path entry: {name}",
            new Win32Exception(error));
    }

    private static LocalEntry MissingOrThrow(string path)
    {
        var error = Marshal.GetLastPInvokeError();
        if (error is 2 or 20)
        {
            return LocalEntry.Missing;
        }

        throw new IOException(
            $"failed to inspect local path without following links: {path}",
            new Win32Exception(error));
    }

    private static Exception MapRegularReadFailure(string path, int error)
    {
        var inner = new Win32Exception(error);
        // macOS socket open 返回 EOPNOTSUPP，Linux 常见为 ENXIO；只按可确认的类型分类。
        if (error == 6 || error == (OperatingSystem.IsLinux() ? 95 : 102))
        {
            try
            {
                if (Inspect(path).Kind == LocalEntryKind.Other)
                {
                    return new LocalPathSecurityException(LocalPathSecurityFailure.UnexpectedType,
                        $"not a regular file: {path}", inner);
                }
            }
            catch (IOException)
            {
                // 元数据不确定时保留原始 open 错误，不引入 owner-only 诊断。
            }
        }

        return error switch
        {
            2 or 20 => new LocalPathSecurityException(LocalPathSecurityFailure.Missing, $"file is missing: {path}", inner),
            1 or 13 => new UnauthorizedAccessException($"file is not readable: {path}", inner),
            _ when error == (OperatingSystem.IsLinux() ? 40 : 62)
                => new LocalPathSecurityException(LocalPathSecurityFailure.ReparsePoint, $"file is a link: {path}", inner),
            _ => new IOException($"failed to open regular file: {path}", inner),
        };
    }

    private static Exception MapOpenFailure(string path, int error)
    {
        try
        {
            PathSecurity.RequireOwnerControlledDirectoryChain(
                Path.GetDirectoryName(Path.GetFullPath(path))
                    ?? throw new IOException($"local file has no parent directory: {path}"));
            var entry = Inspect(path);
            if (entry.Kind != LocalEntryKind.Missing)
            {
                PathSecurity.Require(entry, LocalEntryKind.RegularFile, path);
            }
        }
        catch (LocalPathSecurityException security)
        {
            return security;
        }
        catch (IOException)
        {
            // Preserve the original open error when the follow-up lstat is itself inconclusive.
        }

        return new IOException(
            $"failed to open local file without following links: {path}",
            new Win32Exception(error));
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatX(
        int directoryFileDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags,
        uint mask,
        ref byte buffer);

    // Darwin struct stat ABI 存在架构差异：
    // 1. macOS x64 导出两套 ABI：未带后缀的 `lstat`/`fstat`/`fstatat` 是 32 位 inode 的历史兼容
    //    符号（st_mode 在偏移 8）；若直接调用会把 st_ino 的低 16 位误判为 st_mode，owner-only 路径失败。
    //    现代 64 位 inode 布局（st_mode 在偏移 4）需显式导入 `$INODE64` 符号。
    // 2. macOS arm64（Apple Silicon）自诞生起即原生采用 64 位 inode 布局，libSystem 只导出
    //    `lstat`/`fstat`/`fstatat`，不存在 `$INODE64` 别名符号（调用会抛 EntryPointNotFoundException）。
    //    其未带后缀符号的原生偏移即为 st_mode 在偏移 4 的 64 位 inode 布局。
    // 因此在 arm64 上调用无后缀符号，在 x64 上调用 `$INODE64` 符号。
    private static int LStat(string path, ref byte buffer)
        => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? LStatArm64(path, ref buffer)
            : LStatInode64(path, ref buffer);

    private static int FStat(int descriptor, ref byte buffer)
        => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? FStatArm64(descriptor, ref buffer)
            : FStatInode64(descriptor, ref buffer);

    private static int FStatAt(
        int directoryFileDescriptor,
        string path,
        ref byte buffer,
        int flags)
        => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? FStatAtArm64(directoryFileDescriptor, path, ref buffer, flags)
            : FStatAtInode64(directoryFileDescriptor, path, ref buffer, flags);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStatArm64(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref byte buffer);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStatArm64(int descriptor, ref byte buffer);

    [DllImport("libc", EntryPoint = "fstatat", SetLastError = true)]
    private static extern int FStatAtArm64(
        int directoryFileDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref byte buffer,
        int flags);

    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int LStatInode64(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref byte buffer);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int FStatInode64(int descriptor, ref byte buffer);

    [DllImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true)]
    private static extern int FStatAtInode64(
        int directoryFileDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref byte buffer,
        int flags);

    [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    private static extern int ChangeMode(int descriptor, uint mode);

    [DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
    private static extern int ChangeModePath(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint mode);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern nint SyscallFchmodAt2(
        nint systemCall,
        int directoryFileDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint mode,
        int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int SyncFile(int descriptor);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(
        int directoryFileDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags);

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int MakeDirectory(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint mode);

    [DllImport("libc", EntryPoint = "openx_np", SetLastError = true)]
    private static extern int OpenWithSecurity(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags,
        nint fileSecurity);

    [DllImport("libc", EntryPoint = "mkdirx_np", SetLastError = true)]
    private static extern int MakeDirectoryWithSecurity(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        nint fileSecurity);

    [DllImport("libc", EntryPoint = "filesec_init", SetLastError = true)]
    private static extern nint FileSecurityInit();

    [DllImport("libc", EntryPoint = "filesec_free")]
    private static extern void FileSecurityFree(nint fileSecurity);

    [DllImport("libc", EntryPoint = "filesec_set_property", SetLastError = true)]
    private static extern int FileSecuritySetProperty(
        nint fileSecurity,
        int property,
        nint value);

    [DllImport("libc", EntryPoint = "acl_init", SetLastError = true)]
    private static extern nint AclInit(int count);

    [DllImport("libc", EntryPoint = "acl_free", SetLastError = true)]
    private static extern int AclFree(nint acl);

    [DllImport("libc", EntryPoint = "acl_create_entry", SetLastError = true)]
    private static extern int AclCreateEntry(nint acl, nint entry);

    [DllImport("libc", EntryPoint = "acl_set_tag_type", SetLastError = true)]
    private static extern int AclSetTagType(nint entry, int tag);

    [DllImport("libc", EntryPoint = "acl_set_qualifier", SetLastError = true)]
    private static extern int AclSetQualifier(nint entry, nint qualifier);

    [DllImport("libc", EntryPoint = "acl_set_permset_mask_np", SetLastError = true)]
    private static extern int AclSetPermissionMask(nint entry, ulong mask);

    [DllImport("libc", EntryPoint = "acl_set_fd_np", SetLastError = true)]
    private static extern int AclSetFileDescriptor(int descriptor, nint acl, int type);

    [DllImport("libc", EntryPoint = "mbr_uid_to_uuid", SetLastError = true)]
    private static extern int MapUserIdToUuid(uint userId, nint uuid);

    private static int OpenWithMode(string path, int flags, uint mode)
        => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? OpenWithModeMacArm64(path, flags, 0, 0, 0, 0, 0, 0, mode)
            : OpenWithModeNative(path, flags, mode);

    // Darwin ARM64 将可变参数放到栈上；open 的 mode 属于 ...，不能使用固定三参数 ABI。
    // x0/x1 是 path/flags，填满 x2–x7 后将 mode 放在首个 8 字节栈槽中。
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenWithModeMacArm64(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags,
        nuint x2, nuint x3, nuint x4, nuint x5, nuint x6, nuint x7, nuint mode);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenWithModeNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags,
        uint mode);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int LockFile(int descriptor, int operation);

    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)]
    private static extern nint ReadLink(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        IntPtr buffer,
        nuint bufferSize);

    [DllImport("libc", EntryPoint = "realpath", SetLastError = true)]
    private static extern IntPtr RealPath(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        IntPtr resolved);

    [DllImport("libc", EntryPoint = "realpath$DARWIN_EXTSN", SetLastError = true)]
    private static extern IntPtr RealPathDarwin(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        IntPtr resolved);

    [DllImport("libc", EntryPoint = "free")]
    private static extern void Free(IntPtr memory);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(
        int oldDirectoryFileDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        int newDirectoryFileDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath,
        uint flags);

    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int RenameX(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath,
        uint flags);

    [DllImport("libc", EntryPoint = "renameatx_np", SetLastError = true)]
    private static extern int RenameAtX(
        int oldDirectoryFileDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        int newDirectoryFileDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath,
        uint flags);

    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(
        int directoryFileDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

}
#pragma warning restore CA1416
