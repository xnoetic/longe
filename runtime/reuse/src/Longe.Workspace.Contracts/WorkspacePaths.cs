using Longe.LocalStorage;

namespace Longe.Workspace;

/// <summary>工作区目录与 Session cwd 共用的实际目录身份；允许用户目录别名。</summary>
public static class WorkspacePaths
{
    /// <summary>
    /// 路径是否只命名一个固定的宿主位置、与进程 cwd 和 Windows 当前盘无关（dsh <c>fullyQualifiedWorkspacePath</c>）。
    /// POSIX 要求绝对路径；Windows 只接受盘符根（<c>C:\</c>、<c>C:/</c>）与完整 UNC 根（<c>\\server\share</c>），
    /// 相对路径、盘符相对（<c>C:work</c>）、当前盘根相对（<c>\work</c>、<c>/work</c>）与不完整的 UNC 前缀都不算。
    /// </summary>
    public static bool IsFullyQualified(string path) => IsFullyQualified(path, OperatingSystem.IsWindows());

    /// <summary>
    /// 按指定平台语法判定（上游 <c>platform</c> 参数的等价物），测试借此在任一宿主上核对 Windows 拼写。
    /// Windows 分支逐条对应 <c>node:path.win32</c>：<c>isAbsolute</c> 为真且 <c>parse(path).root</c> 不是单个分隔符；
    /// .NET 的 <see cref="Path.IsPathFullyQualified(string)"/> 只能判定宿主平台，且接受 <c>\\server</c> 这类不完整 UNC 前缀。
    /// </summary>
    public static bool IsFullyQualified(string path, bool windows)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!windows) return path.StartsWith('/');
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && IsWindowsSeparator(path[2])) return true;
        if (path.Length < 2 || !IsWindowsSeparator(path[0]) || !IsWindowsSeparator(path[1])) return false;
        // UNC 根：两个分隔符之后至少一个 server 字符、一段分隔符、至少一个 share 字符；缺任一段时 root 退化为单个分隔符。
        var index = 2;
        while (index < path.Length && !IsWindowsSeparator(path[index])) index++;
        if (index == 2 || index == path.Length) return false;
        while (index < path.Length && IsWindowsSeparator(path[index])) index++;
        return index < path.Length;
    }

    /// <summary>
    /// 已存在目录的 realpath 身份（dsh <c>realpathNormalize</c>，经 <see cref="LocalRealPath.CanonicalizeExisting"/>）：
    /// 父层别名、链接之后的 <c>..</c>、大小写与短名别名都交给 OS 解析。非全限定拼写（<see cref="IsFullyQualified(string)"/>，
    /// 含空串）在任何文件系统访问之前以 <see cref="WorkspaceErrorCodes.PathNotFullyQualified"/> 拒绝，不锚到进程 cwd 或当前盘；
    /// 目录缺席、无法解析（链接环、缺少搜索权限）或不是目录均以 <see cref="WorkspaceErrorCodes.MissingDirectory"/> 拒绝。
    /// </summary>
    public static string CanonicalizeDirectory(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        // 身份不能取决于调用方既不提供、远端也观察不到的宿主进程状态（dsh 2026-09-03 fully-qualified workspace paths）。
        if (!IsFullyQualified(path))
            throw new WorkspaceException(WorkspaceErrorCodes.PathNotFullyQualified, $"Workspace path is not fully qualified: '{path}'");
        if (path.Contains('\0')) throw new ArgumentException("workspace path contains a null character", nameof(path));
        string canonical;
        try
        {
            canonical = LocalRealPath.CanonicalizeExisting(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new WorkspaceException(WorkspaceErrorCodes.MissingDirectory, $"workspace directory cannot be resolved: {path}", error);
        }
        if (!Directory.Exists(canonical))
            throw new WorkspaceException(WorkspaceErrorCodes.MissingDirectory, $"workspace path is not a directory: {canonical}");
        return Path.TrimEndingDirectorySeparator(canonical);
    }

    private static bool IsWindowsSeparator(char value) => value is '\\' or '/';
}
