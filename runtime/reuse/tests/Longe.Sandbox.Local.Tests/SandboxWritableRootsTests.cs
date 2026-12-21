using System.Text.RegularExpressions;
using Longe.Fs.Local;

namespace Longe.Sandbox.Local.Tests;

/// <summary>
/// workspace-write 可写根派生（dsh <c>roots.spec.ts</c>）：模式含义的规范化允许清单。
/// fs 写门与 Seatbelt profile 都从 <see cref="SandboxWritableRoots"/> 派生，这里钉住两者不漂移。
/// </summary>
public sealed class SandboxWritableRootsTests : IDisposable
{
    private readonly string _root = SandboxFixtureDirectory.Create("longe-writable-roots-");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Only_workspace_write_carries_an_allow_list()
    {
        var workspace = SandboxState.CanonicalizeRoot(_root);
        // read-only 不授予任何根；danger-full-access 不设围栏，也就没有允许清单。
        Assert.Empty(SandboxWritableRoots.For(SandboxPolicy.ReadOnly, workspace));
        Assert.Empty(SandboxWritableRoots.For(SandboxPolicy.DangerFullAccess, workspace));
    }

    [Fact]
    public void Workspace_write_grants_the_workspace_and_the_platform_temp_areas_canonically()
    {
        var workspace = SandboxState.CanonicalizeRoot(_root);
        var roots = SandboxWritableRoots.For(SandboxPolicy.WorkspaceWrite, workspace);

        string[] expected = OperatingSystem.IsWindows()
            ? [workspace, SandboxState.CanonicalizeRoot(Path.GetTempPath())]
            : [workspace, SandboxState.CanonicalizeRoot("/tmp"), SandboxState.CanonicalizeRoot(Path.GetTempPath())];
        Assert.Equal(expected.Distinct(StringComparer.Ordinal), roots);
        if (OperatingSystem.IsMacOS())
        {
            // Seatbelt 过滤器与写门都比较解析后的路径：darwin 的 /tmp 就是 /private/tmp，按原拼写授予什么也匹配不上。
            Assert.Contains("/private/tmp", roots);
            Assert.DoesNotContain("/tmp", roots);
        }
    }

    [Fact]
    public void A_workspace_that_is_a_temp_area_is_granted_once()
    {
        var temporary = SandboxState.CanonicalizeRoot(Path.GetTempPath());
        var roots = SandboxWritableRoots.For(SandboxPolicy.WorkspaceWrite, temporary);
        Assert.Equal(temporary, roots[0]);
        Assert.Equal(roots.Count, roots.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void A_relative_temp_dir_is_never_granted()
    {
        // 相对 TMPDIR 若按进程 cwd 解析，就是在授予调用方从未点名的目录。
        var workspace = SandboxState.CanonicalizeRoot(_root);
        var roots = SandboxWritableRoots.For(SandboxPolicy.WorkspaceWrite, workspace, "relative/tmp/");
        string[] expected = OperatingSystem.IsWindows()
            ? [workspace]
            : [workspace, SandboxState.CanonicalizeRoot("/tmp")];
        Assert.Equal(expected.Distinct(StringComparer.Ordinal), roots);
    }

    [Fact]
    public async Task A_missing_temp_dir_keeps_the_fs_target_key_identity()
    {
        // 与上游 canonicalPath 有意不同：缺席路径不回退到原拼写，而是走 Fs target key 的缺席后缀规则
        // （最近已存在祖先的 realpath + 缺席尾段），临时区创建前后都与写门比较的 key 同一身份。
        var missing = Path.Combine(_root, "missing", "tmp");
        var workspace = SandboxState.CanonicalizeRoot(_root);
        var roots = SandboxWritableRoots.For(
            SandboxPolicy.WorkspaceWrite, workspace, missing + Path.DirectorySeparatorChar);
        Assert.Equal((await new LocalFileSystem(_root).ResolveAsync(missing)).TargetKey, roots[^1]);
        if (OperatingSystem.IsMacOS() && _root.StartsWith("/var/", StringComparison.Ordinal))
        {
            Assert.Equal("/private" + missing, roots[^1]);
        }
    }

    [Fact]
    public void An_unresolvable_temp_dir_is_granted_as_spelled()
    {
        if (OperatingSystem.IsWindows()) return;
        var locked = Path.Combine(_root, "locked");
        Directory.CreateDirectory(locked);
        var spelled = Path.Combine(locked, "tmp");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            try
            {
                SandboxState.CanonicalizeRoot(spelled);
                return; // 以 root 运行时权限位拦不住解析，构造不出失败，跳过。
            }
            catch (Exception error) when (error is SandboxException or UnauthorizedAccessException or IOException)
            {
            }

            // 解析错误回退到原拼写（上游 canonicalPath 的保守分支）：非规范拼写匹配不到任何解析后的路径，而不是另造一个根。
            var workspace = SandboxState.CanonicalizeRoot(_root);
            var roots = SandboxWritableRoots.For(SandboxPolicy.WorkspaceWrite, workspace, spelled + Path.DirectorySeparatorChar);
            Assert.Equal(spelled, roots[^1]);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Scoped_write_roots_never_widen_the_session_policy()
    {
        // #1187 复审 #33：ReadOnly 下 scope 不能把写根放回来；WorkspaceWrite 取交集；
        // DangerFullAccess 下会话自身无围栏，scope 就是唯一上界。
        var workspace = SandboxState.CanonicalizeRoot(_root);
        var nested = SandboxState.CanonicalizeRoot(Path.Combine(_root, "nested"));
        Assert.Empty(SandboxWritableRoots.ScopedFor(SandboxPolicy.ReadOnly, workspace, [workspace]));
        Assert.Equal(
            [nested],
            SandboxWritableRoots.ScopedFor(SandboxPolicy.WorkspaceWrite, workspace, [nested]));
        Assert.Equal(
            [workspace],
            SandboxWritableRoots.ScopedFor(SandboxPolicy.DangerFullAccess, workspace, [workspace]));
    }

    [Fact]
    public void Scoped_write_roots_intersect_along_path_containment()
    {
        // 交集按包含关系取更窄的一侧：会话写根更深时取会话写根（不是无脑沿用 scope 根）；
        // 两棵树不相交时这对授权整体消失。
        var parent = SandboxState.CanonicalizeRoot(_root);
        var child = SandboxState.CanonicalizeRoot(Path.Combine(_root, "child"));
        var sibling = SandboxState.CanonicalizeRoot(Path.Combine(_root, "sibling"));
        Assert.Equal([child], SandboxWritableRoots.Intersect([parent], [child]));
        Assert.Equal([child], SandboxWritableRoots.Intersect([child], [parent]));
        Assert.Empty(SandboxWritableRoots.Intersect([child], [sibling]));
        Assert.Empty(SandboxWritableRoots.Intersect([], [parent]));
    }

    [Fact]
    public void Seatbelt_profile_grants_exactly_the_shared_writable_roots()
    {
        // fence 与 runner 的一致是派生出来的：profile 的 subpath 授权逐项等于共享清单，没有别的写根。
        var workspace = SandboxState.CanonicalizeRoot(_root);
        Assert.Equal(
            SandboxWritableRoots.For(SandboxPolicy.WorkspaceWrite, workspace),
            SubpathGrants(SeatbeltProfile.Build(SandboxPolicy.WorkspaceWrite, workspace)));
        Assert.Empty(SubpathGrants(SeatbeltProfile.Build(SandboxPolicy.ReadOnly, workspace)));
    }

    private static string[] SubpathGrants(string profile)
        => Regex.Matches(profile, """\(subpath "((?:[^"\\]|\\.)*)"\)""")
            .Select(match => Regex.Replace(match.Groups[1].Value, """\\(.)""", "$1"))
            .ToArray();
}
