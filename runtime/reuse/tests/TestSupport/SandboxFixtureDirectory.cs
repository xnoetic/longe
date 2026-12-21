using Longe.LocalStorage;
using Longe.Sandbox;
using Longe.Sandbox.Local;

/// <summary>
/// 沙箱夹具目录：分配在自动临时区写授权之外（dsh <c>scripts/snapshot-workspace-parent.ts</c>）。
/// workspace-write 自动授予 <c>/tmp</c> 与用户临时目录，"workspace 之外的写被拒绝"只有在
/// workspace 与兄弟目录都不落在这些根之下时才有意义。
/// </summary>
internal static class SandboxFixtureDirectory
{
    /// <summary>在临时区写授权之外创建一个 owner-only 目录并返回其完整路径；调用方负责删除。</summary>
    internal static string Create(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        var name = "." + prefix + Guid.NewGuid().ToString("N");
        string path;
        try
        {
            path = Path.Combine(OutsideTempParent(), name);
            OwnerOnlyPath.EnsureDirectory(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 不可写的父目录无法承载兄弟目录，退回用户主目录（上游 EACCES/EPERM/EROFS 分支）。
            path = Path.Combine(Home(), name);
            OwnerOnlyPath.EnsureDirectory(path);
        }

        AssertOutsideTemp(path);
        return path;
    }

    /// <summary>
    /// 优先用用户临时目录的父目录（macOS 的 <c>/var/folders/…/</c>，与 <c>T/</c> 同级）；临时目录
    /// 就是系统 <c>/tmp</c>、父目录是文件系统根或落在 <c>/tmp</c> 之下时退回用户主目录。
    /// 判定一律用规范身份，返回值则沿用 TMPDIR 的原拼写（与 <see cref="Directory.CreateTempSubdirectory"/>
    /// 的夹具一致，调用方可以借 macOS 的 <c>/var</c> → <c>/private/var</c> 构造别名拼写）。
    /// </summary>
    private static string OutsideTempParent()
    {
        var temporary = SandboxState.CanonicalizeRoot(Path.GetTempPath());
        var parent = Path.GetDirectoryName(temporary);
        if (parent is null || Path.GetPathRoot(parent) == parent)
        {
            return Home();
        }

        if (!OperatingSystem.IsWindows())
        {
            var systemTemporary = SandboxState.CanonicalizeRoot("/tmp");
            if (temporary == systemTemporary || IsUnder(systemTemporary, parent))
            {
                return Home();
            }
        }

        // TMPDIR 自身是链接时，原拼写的父目录并不是临时目录真正的父目录，此时改用规范父目录。
        var spelled = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
        return spelled is not null && SandboxState.CanonicalizeRoot(spelled) == parent ? spelled : parent;
    }

    private static void AssertOutsideTemp(string path)
    {
        var canonical = SandboxState.CanonicalizeRoot(path);
        var temporary = SandboxState.CanonicalizeRoot(Path.GetTempPath());
        foreach (var root in SandboxWritableRoots.For(SandboxPolicy.WorkspaceWrite, temporary))
        {
            if (IsUnder(root, canonical))
            {
                throw new InvalidOperationException(
                    $"sandbox fixture {path} must be outside temporary writable root {root}");
            }
        }
    }

    private static string Home()
        => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home
            ? home
            : throw new InvalidOperationException("current user profile directory is unavailable");

    private static bool IsUnder(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
