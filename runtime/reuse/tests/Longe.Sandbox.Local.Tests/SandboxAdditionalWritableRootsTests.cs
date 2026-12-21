using System.Text.RegularExpressions;
using Cordis;
using Longe.Core;
using Longe.Core.Session;
using Longe.LocalStorage;

namespace Longe.Sandbox.Local.Tests;

/// <summary>
/// 显式额外可写根（dsh #6450 <c>additionalWritableRoots</c>，roots.spec.ts / policy.spec.ts / fs-sandbox.spec.ts）：
/// 配置期只校验绝对与无 NUL，enforcing 侧每次派生都要求存在的物理目录、拒绝符号链接
/// （<see cref="SandboxErrorCodes.InvalidRoot"/>）；seatbelt profile 与 fs 写门同一份派生；
/// read-only 下额外根不授予任何东西，授予与会话工作目录无关。
/// </summary>
public sealed class SandboxAdditionalWritableRootsTests : IDisposable
{
    private readonly string _root = SandboxFixtureDirectory.Create("longe-extra-ws-");
    private readonly string _extra = SandboxFixtureDirectory.Create("longe-extra-root-");
    private readonly string _outside = SandboxFixtureDirectory.Create("longe-extra-outside-");

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_extra, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    [Fact]
    public void Config_time_normalization_requires_absolute_nul_free_paths_and_dedupes_in_order()
    {
        var extra = LocalRealPath.CanonicalizeExisting(_extra);
        var other = LocalRealPath.CanonicalizeExisting(_outside);
        Assert.Equal(
            [extra, other],
            SessionSandboxPolicyState.NormalizeAdditionalWritableRoots([extra, other, extra]));
        Assert.Empty(SessionSandboxPolicyState.NormalizeAdditionalWritableRoots(null));
        foreach (var invalid in new[] { "relative/dir", "", extra + "\0x" })
        {
            var failure = Assert.Throws<SandboxException>(
                () => SessionSandboxPolicyState.NormalizeAdditionalWritableRoots([invalid]));
            Assert.Equal(SandboxErrorCodes.InvalidRoot, failure.Code);
        }

        // 配置期不触碰文件系统：缺席目录在这里通过，由 enforcing provider 在使用时拒绝。
        var missing = Path.Combine(extra, "missing");
        Assert.Equal([missing], new SessionSandboxPolicyState(SandboxPolicy.ReadOnly, additionalWritableRoots: [missing])
            .AdditionalWritableRoots);
    }

    [Fact]
    public void Additional_roots_follow_the_workspace_only_under_workspace_write()
    {
        var workspace = SandboxState.CanonicalizeRoot(_root);
        var extra = LocalRealPath.CanonicalizeExisting(_extra);
        var roots = SandboxWritableRoots.For(SandboxPolicy.WorkspaceWrite, workspace, [extra, extra]);

        Assert.Equal(workspace, roots[0]);
        Assert.Equal(extra, roots[1]);
        Assert.Equal(roots.Count, roots.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            SandboxWritableRoots.For(SandboxPolicy.WorkspaceWrite, workspace).Skip(1),
            roots.Skip(2));
        Assert.Equal([workspace, extra], SandboxWritableRoots.WorkspaceRoots(SandboxPolicy.WorkspaceWrite, workspace, [extra]));
        // read-only 不授予任何东西，连坏根都不校验；danger-full-access 不设围栏。
        Assert.Empty(SandboxWritableRoots.For(SandboxPolicy.ReadOnly, workspace, ["/definitely/missing"]));
        Assert.Empty(SandboxWritableRoots.For(SandboxPolicy.DangerFullAccess, workspace, ["/definitely/missing"]));
    }

    [Fact]
    public void Invalid_additional_roots_fail_with_sandbox_invalid_root()
    {
        var workspace = SandboxState.CanonicalizeRoot(_root);
        var extra = LocalRealPath.CanonicalizeExisting(_extra);
        var file = Path.Combine(extra, "file.txt");
        File.WriteAllText(file, "x");
        var cases = new List<string>
        {
            "relative/dir",
            Path.Combine(extra, "missing"),
            file,
        };
        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(_outside, "link");
            Directory.CreateSymbolicLink(link, extra);
            cases.Add(LocalRealPath.CanonicalizeExisting(_outside) + Path.DirectorySeparatorChar + "link");
            // 词法 `..` 不是别名：绝对拼写规范化后等于物理路径即接受（上游 resolve(path) 比较）。
            Directory.CreateDirectory(Path.Combine(extra, "sub"));
            Assert.Equal(
                [workspace, extra],
                SandboxWritableRoots.WorkspaceRoots(
                    SandboxPolicy.WorkspaceWrite, workspace, [Path.Combine(extra, "sub", "..")]));
        }

        foreach (var invalid in cases)
        {
            var failure = Assert.Throws<SandboxException>(
                () => SandboxWritableRoots.For(SandboxPolicy.WorkspaceWrite, workspace, [extra, invalid]));
            Assert.Equal(SandboxErrorCodes.InvalidRoot, failure.Code);
        }
    }

    [Fact]
    public void Seatbelt_profile_grants_the_same_additional_roots_as_the_fs_gate()
    {
        var workspace = SandboxState.CanonicalizeRoot(_root);
        var extra = LocalRealPath.CanonicalizeExisting(_extra);
        Assert.Equal(
            SandboxWritableRoots.For(SandboxPolicy.WorkspaceWrite, workspace, [extra]),
            SubpathGrants(SeatbeltProfile.Build(SandboxPolicy.WorkspaceWrite, workspace, [extra])));
        Assert.Empty(SubpathGrants(SeatbeltProfile.Build(SandboxPolicy.ReadOnly, workspace, [extra])));
        var link = Path.Combine(_outside, "profile-link");
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, extra);
            var failure = Assert.Throws<SandboxException>(
                () => SeatbeltProfile.Build(SandboxPolicy.WorkspaceWrite, workspace, [link]));
            Assert.Equal(SandboxErrorCodes.InvalidRoot, failure.Code);
        }
    }

    [Fact]
    public async Task Fs_gate_allows_additional_roots_under_workspace_write_and_denies_elsewhere()
    {
        var extra = LocalRealPath.CanonicalizeExisting(_extra);
        var policies = new SessionSandboxPolicyState(SandboxPolicy.WorkspaceWrite, additionalWritableRoots: [extra]);
        var fs = new SandboxedFileSystem(new SessionSandboxState(
            policies,
            new SandboxState(SandboxPolicy.WorkspaceWrite, SandboxEnforcement.None, _root)));
        var session = CreateSession(_root);
        using var ambient = AmbientSession.Bind(session);

        var granted = await fs.ResolveAsync(Path.Combine(extra, "granted.txt"));
        await fs.WriteTextAsync(granted, "extra");
        Assert.Equal("extra", await File.ReadAllTextAsync(granted.TargetKey));
        await fs.WriteBytesAsync(granted, new byte[] { 0, 255 });
        Assert.Equal(new byte[] { 0, 255 }, await fs.ReadBytesAsync(granted, 2));

        var outside = await fs.ResolveAsync(Path.Combine(_outside, "denied.txt"));
        var denied = await Assert.ThrowsAsync<SandboxException>(() => fs.WriteTextAsync(outside, "x").AsTask());
        Assert.Equal(SandboxErrorCodes.WriteDenied, denied.Code);
        var binaryDenied = await Assert.ThrowsAsync<SandboxException>(() => fs.WriteBytesAsync(outside, default).AsTask());
        Assert.Equal(SandboxErrorCodes.WriteDenied, binaryDenied.Code);
        Assert.False(File.Exists(outside.TargetKey));

        // read-only 会话：额外根不授予任何东西。
        var readOnly = new SandboxedFileSystem(new SessionSandboxState(
            new SessionSandboxPolicyState(SandboxPolicy.ReadOnly, additionalWritableRoots: [extra]),
            new SandboxState(SandboxPolicy.ReadOnly, SandboxEnforcement.None, _root)));
        var readOnlyTarget = await readOnly.ResolveAsync(Path.Combine(extra, "read-only.txt"));
        var readOnlyDenied = await Assert.ThrowsAsync<SandboxException>(
            () => readOnly.WriteTextAsync(readOnlyTarget, "x").AsTask());
        Assert.Equal(SandboxErrorCodes.WriteDenied, readOnlyDenied.Code);
    }

    [Fact]
    public async Task Fs_gate_rejects_a_grant_that_became_a_symlink_with_sandbox_invalid_root()
    {
        if (OperatingSystem.IsWindows()) return;
        var extra = LocalRealPath.CanonicalizeExisting(_extra);
        var grant = Path.Combine(extra, "grant");
        Directory.CreateDirectory(grant);
        var fs = new SandboxedFileSystem(new SessionSandboxState(
            new SessionSandboxPolicyState(SandboxPolicy.WorkspaceWrite, additionalWritableRoots: [grant]),
            new SandboxState(SandboxPolicy.WorkspaceWrite, SandboxEnforcement.None, _root)));
        var session = CreateSession(_root);
        using var ambient = AmbientSession.Bind(session);
        var before = await fs.ResolveAsync(Path.Combine(grant, "a.txt"));
        await fs.WriteTextAsync(before, "ok");

        // 授予在每次调用时重新校验：目录被换成指向别处的链接后，写入以 InvalidRoot 失败而不是跟随链接。
        Directory.Delete(grant, recursive: true);
        Directory.CreateSymbolicLink(grant, _outside);
        var after = await fs.ResolveAsync(Path.Combine(_outside, "b.txt"));
        var failure = await Assert.ThrowsAsync<SandboxException>(() => fs.WriteTextAsync(after, "x").AsTask());
        Assert.Equal(SandboxErrorCodes.InvalidRoot, failure.Code);
        Assert.False(File.Exists(Path.Combine(_outside, "b.txt")));
    }

    [Fact]
    public void Snapshot_carries_the_policy_grant_independent_of_the_session_working_directory()
    {
        // 授予来自策略 authority 的显式声明，不随会话 cwd 推导：不同 cwd 的会话拿到同一份额外根。
        var extra = LocalRealPath.CanonicalizeExisting(_extra);
        var state = new SessionSandboxState(
            new SessionSandboxPolicyState(SandboxPolicy.WorkspaceWrite, additionalWritableRoots: [extra]),
            new SandboxState(SandboxPolicy.WorkspaceWrite, SandboxEnforcement.None, _root));
        var first = state.Snapshot(CreateSession(_root));
        var second = state.Snapshot(CreateSession(_outside));
        Assert.Equal([extra], first.AdditionalWritableRoots);
        Assert.Equal([extra], second.AdditionalWritableRoots);
        Assert.NotEqual(first.WorkspaceRoot, second.WorkspaceRoot);
        Assert.Empty(new SessionSandboxState(
            new SessionSandboxPolicyState(SandboxPolicy.WorkspaceWrite),
            new SandboxState(SandboxPolicy.WorkspaceWrite, SandboxEnforcement.None, _root))
            .Snapshot(CreateSession(_root)).AdditionalWritableRoots);
    }

    private static ISession CreateSession(string cwd)
    {
        var id = SessionId.Create();
        return new InMemorySession(new Context(), id, header: new SessionHeader(id, 1, cwd: cwd));
    }

    private static string[] SubpathGrants(string profile)
        => Regex.Matches(profile, """\(subpath "((?:[^"\\]|\\.)*)"\)""")
            .Select(match => Regex.Replace(match.Groups[1].Value, """\\(.)""", "$1"))
            .ToArray();
}
