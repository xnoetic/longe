using System.Security.AccessControl;
using System.Security.Principal;

namespace Longe.LocalStorage.Tests;

public sealed class ReadOnlyFileTests : IDisposable
{
    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-readonly-");
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private LocalPathIdentity Stage(string path, string content = "candidate")
    {
        using var stream = OwnerOnlyPath.OpenFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
        var identity = OwnerOnlyPath.CaptureFile(stream);
        OwnerOnlyPath.SealReadOnlyFile(stream, identity);
        return identity;
    }

    /// <summary>
    /// 同 authority 的<strong>显式</strong>权限篡改：POSIX 把 mode 改回 0600，Windows 把 DACL 换成
    /// owner FullControl。
    /// </summary>
    /// <remarks>
    /// 不能用 <see cref="OwnerOnlyPath.OpenFile(string, FileMode, FileAccess, FileShare, FileOptions)"/> 当篡改工具：
    /// 它的收紧分支只在「当前不满足 owner-only」时执行（<c>OwnerOnlyPath.OpenFile</c>），而只读封条在
    /// Windows 上本身就是 owner-only DACL（`IsPrivate` 只要求 allow 全为 owner），所以那边不会解开封印；
    /// POSIX 的 `IsPrivate` 是严格 `0600`，`0400` 封条不满足，于是同一次 open 会 chmod 0600 —— 这就是
    /// 旧夹具「通用 owner open 在两平台都会放宽」的平台假设。显式篡改才能表达「同 authority 改了权限」。
    /// </remarks>
    private static void WidenOwnerWritable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void Readonly_publication_reopen_and_exact_cleanup_preserve_protection()
    {
        var staging = Path.Combine(_root, "staging");
        var target = Path.Combine(_root, "target");
        var identity = Stage(staging);
        Assert.True(AtomicFile.TryPublishNewReadOnlyFile(staging, identity, target));
        using (var input = OwnerOnlyPath.OpenReadOnlyFile(target))
        {
            Assert.False(input.CanWrite);
            Assert.Equal((byte)'c', input.ReadByte());
            OwnerOnlyPath.ValidateReadOnlyFile(input, identity);
        }
        var captured = OwnerOnlyPath.CaptureReadOnlyFile(target);
        OwnerOnlyPath.ValidateReadOnlyFile(target, captured);
        Assert.ThrowsAny<UnauthorizedAccessException>(() =>
        {
            using var writable = new FileStream(target, FileMode.Open, FileAccess.Write);
        });
        OwnerOnlyPath.DeleteFile(target, captured);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void Validation_rejects_widening_without_repair_but_open_can_protect_an_owned_existing_file()
    {
        var path = Path.Combine(_root, "existing");
        var identity = Stage(path);
        // 同 authority 显式篡改权限后，严格复核必须报 Permissions（两平台同一断言）。
        WidenOwnerWritable(path);
        var error = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.ValidateReadOnlyFile(path, identity));
        Assert.Equal(LocalPathSecurityFailure.Permissions, error.Failure);
        using (var writable = new FileStream(path, FileMode.Open, FileAccess.Write)) Assert.True(writable.CanWrite);
        // 暴露路径重新建立保护：修复后仍能按原 identity 复验通过。
        using (var input = OwnerOnlyPath.OpenReadOnlyFile(path)) OwnerOnlyPath.ValidateReadOnlyFile(input, identity);
    }

    /// <summary>
    /// 通用 owner open 对只读封条的放宽行为是<strong>平台相关</strong>的：POSIX 的 `IsPrivate` 只认 `0600`，
    /// 所以 `0400` 封条会被同一次 open 的收紧分支 chmod 回 `0600`（封印被解开）；Windows 的封条 DACL
    /// 已是 owner-only，`IsPrivate` 为真，收紧分支不执行，封印保留。两个分支都是当前产品的真实语义，
    /// 这条用例把它钉成显式契约，避免以后有人把它当跨平台不变式。
    /// </summary>
    [Fact]
    public void Generic_owner_open_unseals_a_read_only_file_only_on_posix()
    {
        var path = Path.Combine(_root, "generic");
        var identity = Stage(path);
        using (OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
        if (OperatingSystem.IsWindows())
        {
            // Windows：通用 owner open 不会解开封印⇒ 严格复核必须**通过**（不抛），且 plain 写入仍被拒。
            OwnerOnlyPath.ValidateReadOnlyFile(path, identity);
            Assert.Throws<UnauthorizedAccessException>(() =>
            {
                using var writable = new FileStream(path, FileMode.Open, FileAccess.Write);
            });
            using var input = OwnerOnlyPath.OpenReadOnlyFile(path);
            OwnerOnlyPath.ValidateReadOnlyFile(input, identity);
            return;
        }

        var error = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.ValidateReadOnlyFile(path, identity));
        Assert.Equal(LocalPathSecurityFailure.Permissions, error.Failure);
        using (var writable = new FileStream(path, FileMode.Open, FileAccess.Write)) Assert.True(writable.CanWrite);
    }

    [Fact]
    public void Readonly_publication_keeps_concurrent_winner_and_allows_loser_cleanup()
    {
        var staging = Path.Combine(_root, "staging");
        var target = Path.Combine(_root, "target");
        var identity = Stage(staging);
        Assert.False(AtomicFile.TryPublishNewFile(staging, identity, target,
            new AtomicFileTestHooks { BeforeNoReplaceMove = (_, destination) => Stage(destination, "winner") }, readOnly: true));
        OwnerOnlyPath.ValidateReadOnlyFile(staging, identity);
        Assert.Equal("winner", File.ReadAllText(target));
        OwnerOnlyPath.DeleteFile(staging, identity);
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void Readonly_publication_rejects_permission_change_before_move()
    {
        var staging = Path.Combine(_root, "staging");
        var target = Path.Combine(_root, "target");
        var identity = Stage(staging);
        var error = Assert.Throws<LocalPathSecurityException>(() => AtomicFile.TryPublishNewFile(staging, identity, target,
            new AtomicFileTestHooks
            {
                BeforeNoReplaceMove = (source, _) =>
                {
                    // 显式篡改：通用 owner open 在 Windows 不会解开只读封条，见 WidenOwnerWritable。
                    WidenOwnerWritable(source);
                },
            }, readOnly: true));
        Assert.Equal(LocalPathSecurityFailure.Permissions, error.Failure);
        Assert.False(File.Exists(target));
        OwnerOnlyPath.DeleteFile(staging, identity);
    }

    [Fact]
    public void Readonly_validation_rejects_replacement_identity()
    {
        var path = Path.Combine(_root, "original");
        var identity = Stage(path);
        File.Move(path, Path.Combine(_root, "displaced"));
        Stage(path);
        var error = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.ValidateReadOnlyFile(path, identity));
        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, error.Failure);
    }

    [Fact]
    public void Readonly_parent_swap_rollback_restores_sealed_staging()
    {
        if (OperatingSystem.IsWindows()) return;
        var parent = Path.Combine(_root, "target-parent");
        OwnerOnlyPath.EnsureDirectory(parent);
        var staging = Path.Combine(_root, "staging");
        var identity = Stage(staging);
        var displaced = Path.Combine(_root, "displaced-parent");
        try
        {
            Assert.Throws<LocalPathSecurityException>(() => AtomicFile.TryPublishNewFile(staging, identity,
                Path.Combine(parent, "target"), new AtomicFileTestHooks
                {
                    BeforePublicationSyscall = (_, _) =>
                    {
                        Directory.Move(parent, displaced);
                        Directory.CreateSymbolicLink(parent, displaced);
                    },
                }, readOnly: true));
            Assert.False(File.Exists(Path.Combine(displaced, "target")));
            OwnerOnlyPath.ValidateReadOnlyFile(staging, identity);
            Assert.Equal("candidate", File.ReadAllText(staging));
        }
        finally
        {
            if (Directory.Exists(displaced))
            {
                Directory.Delete(parent);
                Directory.Move(displaced, parent);
            }
        }
    }
}
