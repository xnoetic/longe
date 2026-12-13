namespace Longe.LocalStorage;

public static partial class OwnerOnlyPath
{
    /// <summary>
    /// 为 <see cref="CaptureDirectory(string, bool)"/> 捕获过的 owner-only 私有目录打开一个 exact-directory lease：
    /// 先取得目录 handle（Windows 不共享 delete；POSIX no-follow 目录 fd），再在 handle 上核对 identity、
    /// 类型与 owner-only，最后复核路径与祖先链仍解析到该 handle。打开不等待：已有他人以 DELETE 访问
    /// 持有该目录时立即失败。阻止与不阻止的边界见 <see cref="OwnerOnlyDirectoryLease"/>。
    /// </summary>
    /// <param name="path">目录路径。</param>
    /// <param name="identity">由 <see cref="CaptureDirectory(string, bool)"/> 返回的目录 identity。</param>
    /// <returns>调用方必须在外部使用结束、清理该目录之前 dispose 的 lease。</returns>
    /// <exception cref="LocalPathSecurityException">identity 不符、链接/重解析点、非目录或不是 owner-only。</exception>
    /// <exception cref="LocalPathLeaseException">Windows 上另一个 handle 以 DELETE 访问持有该目录（共享冲突）。</exception>
    public static OwnerOnlyDirectoryLease OpenDirectoryLease(string path, LocalPathIdentity identity)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.Kind != LocalEntryKind.Directory)
        {
            throw new ArgumentException("identity was not captured for a directory", nameof(identity));
        }

        // no-follow 打开遇到链接只会报通用 I/O 错误：先按条目类型归类为 LocalPathSecurityException。
        var full = Path.GetFullPath(path);
        PathSecurity.Require(PathSecurity.Inspect(full), LocalEntryKind.Directory, full);
        try
        {
            return new OwnerOnlyDirectoryLease(
                AtomicPublicationDirectory.Open(full, identity.Entry, requirePrivate: true),
                identity);
        }
        catch (IOException ex) when (OperatingSystem.IsWindows()
            && ex is not LocalPathSecurityException
            && ex.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: WindowsPathSecurity.ErrorSharingViolation })
        {
            throw new LocalPathLeaseException(
                $"local directory is held by another handle with delete access: {path}",
                ex);
        }
    }
}

/// <summary>
/// 持有一个已验证 owner-only 私有目录的 exact handle，供调用方在外部进程使用该目录期间钉住它。
/// Windows 上 handle 不共享 delete：持有期间任何以 DELETE 访问打开该目录的请求（重命名、移动、
/// 删除该目录本身都需要）都以共享冲突失败；目录内子项的创建、改写、重命名与删除不受影响，同一用户
/// 仍可改写其中的文件。POSIX 上目录 fd 不阻止 <c>rename(2)</c>：lease 只把复核绑定到 exact inode，
/// <see cref="Validate"/> 能检出持有期间未恢复的替换，换走又换回（ABA）不可检出。lease 只钉住叶目录
/// 本身，不保证祖先路径不被替换；祖先链由 <see cref="Validate"/> 在调用时刻复核。
/// </summary>
public sealed class OwnerOnlyDirectoryLease : IDisposable
{
    private readonly AtomicPublicationDirectory _authority;
    private bool _disposed;

    internal OwnerOnlyDirectoryLease(AtomicPublicationDirectory authority, LocalPathIdentity identity)
    {
        _authority = authority;
        Identity = identity;
    }

    /// <summary>被持有目录的规范化绝对路径。</summary>
    public string Path => _authority.Path;

    /// <summary>打开时核对过的 exact identity。</summary>
    public LocalPathIdentity Identity { get; }

    /// <summary>
    /// 复核 handle 仍是 <see cref="Identity"/> 指向的目录、路径（含祖先链）此刻仍解析到同一对象且仍 owner-only。
    /// </summary>
    /// <exception cref="LocalPathSecurityException">目录被替换、出现链接/重解析点、类型或权限不符。</exception>
    public void Validate()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _authority.ValidatePath();
    }

    /// <summary>释放目录 handle（幂等）；之后目录可被重命名或删除。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _authority.Dispose();
    }
}
