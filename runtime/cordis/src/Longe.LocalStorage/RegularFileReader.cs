namespace Longe.LocalStorage;

/// <summary>读取普通文件的类型验证入口；不声明沙箱包含或 owner-only 权限策略。</summary>
public static class RegularFileReader
{
    /// <summary>
    /// 以只读方式打开并验证实际 handle 为 regular file。不要求当前 owner，也不修改 mode/DACL。
    /// 拒绝最后一段的链接；POSIX 使用非阻塞 open，避免路径换成 FIFO 后挂起。
    /// </summary>
    public static FileStream OpenRead(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        const FileOptions options = FileOptions.Asynchronous | FileOptions.SequentialScan;
        if (OperatingSystem.IsWindows())
        {
            return WindowsPathSecurity.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.Read, options,
                requireCurrentOwner: false);
        }

        return UnixPathSecurity.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.Read, options,
            requireCurrentOwner: false);
    }
}
