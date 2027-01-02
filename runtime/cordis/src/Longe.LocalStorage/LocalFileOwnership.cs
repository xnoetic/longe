namespace Longe.LocalStorage;

/// <summary>
/// M18 (#428). 单文件的类别、属主与权限探查，与 <see cref="LocalPathProbe"/> 共用 <see cref="PathSecurity"/> 的同一次 no-follow 判别。
/// </summary>
public static class LocalFileOwnership
{
    /// <summary>
    /// 目标为常规文件（非符号链接）时返回 <see langword="true"/>，并报告是否归当前进程用户所有及其 Unix 权限位。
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
}
