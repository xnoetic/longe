namespace Longe.LocalStorage;

/// <summary>
/// no-follow 路径探查的 entry 类别（POSIX lstat / Windows FILE_FLAG_OPEN_REPARSE_POINT
/// 语义）：只判别最终路径分量本身，链接不解析到目标。
/// </summary>
public enum LocalPathEntryKind
{
    /// <summary>常规文件。</summary>
    RegularFile,

    /// <summary>目录。</summary>
    Directory,

    /// <summary>符号链接或 reparse point 本身。</summary>
    SymbolicLink,

    /// <summary>fifo、socket、设备等非常规 entry。</summary>
    Other,
}

/// <summary>
/// 单次 no-follow 路径探查的完整结果：entry 类别、设备/inode 身份与当前用户目录信任判定。
/// </summary>
/// <param name="Kind">entry 类别；缺席时为 <see langword="null"/>。</param>
/// <param name="Identity">文件系统身份（POSIX dev:ino / Windows volume:fileId）；缺席时为空字符串。</param>
/// <param name="IsTrustedOwnerDirectory">是否为当前有效主体所有且非 group/other 可写的真实目录。</param>
public readonly record struct LocalPathProbeResult(
    LocalPathEntryKind? Kind,
    string Identity,
    bool IsTrustedOwnerDirectory);

/// <summary>
/// 路径级 no-follow 类别探查：本面上层（Fs lstat、workspace 边界判定、spill 清扫）需要区分
/// "链接本身"与"链接目标"，共享 <see cref="PathSecurity"/> 的同一次 syscall 判别，
/// 不重建第二套 stat 管线。
/// </summary>
public static class LocalPathProbe
{
    /// <summary>
    /// 判别 <paramref name="path"/> 的 entry 类别；entry 缺席（ENOENT/ENOTDIR）返回
    /// <see langword="null"/>，其余元数据故障（权限、I/O）原样上抛而不是伪装成缺席。
    /// </summary>
    /// <param name="path">要探查的绝对路径。</param>
    /// <returns>entry 类别，或缺席时为 <see langword="null"/>。</returns>
    public static LocalPathEntryKind? InspectKind(string path)
        => Inspect(path).Kind;

    /// <summary>
    /// 单次 no-follow 探查 <paramref name="path"/> 的类别、身份与当前用户目录信任状态。
    /// </summary>
    /// <param name="path">要探查的路径。</param>
    /// <returns>单次探查结果。</returns>
    public static LocalPathProbeResult Inspect(string path)
    {
        var entry = PathSecurity.Inspect(path);
        var kind = entry.Kind switch
        {
            LocalEntryKind.Missing => (LocalPathEntryKind?)null,
            LocalEntryKind.RegularFile => LocalPathEntryKind.RegularFile,
            LocalEntryKind.Directory => LocalPathEntryKind.Directory,
            LocalEntryKind.ReparsePoint => LocalPathEntryKind.SymbolicLink,
            _ => LocalPathEntryKind.Other,
        };
        return new LocalPathProbeResult(kind, entry.Identity, IsTrustedDirectory(entry));
    }

    /// <summary>
    /// 校验从现有祖先到 <paramref name="path"/> 的目录链不含符号链接且受当前用户或受信任系统根控制。
    /// </summary>
    /// <param name="path">待校验的目录路径。</param>
    public static void RequireOwnerControlledDirectoryChain(string path)
        => PathSecurity.RequireOwnerControlledDirectoryChain(path);

    /// <summary>
    /// M18 (#428). 单次 no-follow 校验目标是否为常规文件（非符号链接），并报告是否归属当前进程用户及其 Unix 权限位。
    /// </summary>
    public static bool TryInspectRegularFile(string path, out bool ownedByCurrentUser, out UnixFileMode? unixMode)
    {
        var entry = PathSecurity.Inspect(path);
        ownedByCurrentUser = false;
        unixMode = entry.UnixMode;
        if (entry.Kind != LocalEntryKind.RegularFile)
            return false;
        ownedByCurrentUser = OperatingSystem.IsWindows()
            ? string.Equals(entry.Owner, WindowsPathSecurity.CurrentOwner, StringComparison.Ordinal)
            : string.Equals(entry.Owner, UnixPathSecurity.CurrentOwner, StringComparison.Ordinal);
        return true;
    }

    private static bool IsTrustedDirectory(LocalEntry entry)
    {
        if (entry.Kind != LocalEntryKind.Directory)
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return string.Equals(entry.Owner, WindowsPathSecurity.CurrentOwner, StringComparison.Ordinal);
        }

        if (!string.Equals(entry.Owner, UnixPathSecurity.CurrentOwner, StringComparison.Ordinal))
        {
            return false;
        }

        var mode = entry.UnixMode;
        return mode is not null
            && (mode.Value & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0;
    }
}
