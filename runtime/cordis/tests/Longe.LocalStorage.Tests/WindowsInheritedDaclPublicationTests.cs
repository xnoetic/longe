#pragma warning disable CA1416 // 该套件自身以 OperatingSystem.IsWindows() 门禁
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Longe.LocalStorage;

namespace Longe.LocalStorage.Tests;

/// <summary>
/// #1249：Windows <c>File.Replace</c>（<c>ReplaceFileW</c>）不保留被替换文件的 DACL——它取
/// 「被替换条目的非继承 ACE + 替换条目所在目录（私有 staging 目录）的继承 ACE」。目标 DACL
/// 全部来自父目录继承时（git 检出的普通文件就是这种），发布后只剩 staging 目录那条 owner-only
/// ACE：receipt 复核如实报出权限不一致，回滚的 syscall-gap 比对同样失配，于是第一次写入
/// 报 <c>atomic replace syscall published unexpected target permissions</c>、内容已经替换、
/// 用户仓库里留下 <c>.staging-*/displaced</c>，重试一次才成功。
///
/// 既有 LocalStorage 测试全在 owner-only（protected）临时目录里跑，那种目录里 syscall 前后
/// DACL 恰好等价，所以从未覆盖这条路径。这里的用例都在**非受保护、带继承 ACE** 的目录里跑，
/// 与真实用户仓库一致。
/// </summary>
public sealed class WindowsInheritedDaclPublicationTests : IDisposable
{
    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-inherited-dacl-");

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.Delete(_root, recursive: true);
            return;
        }

        // 先把继承来的宽权限收回私有，再删目录：否则继承 ACE 会让递归删除在别的
        // 主体名下留下痕迹。
        foreach (var directory in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories)
            .Prepend(_root))
        {
            try
            {
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(
                    WindowsIdentity.GetCurrent().User!,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                new DirectoryInfo(directory).SetAccessControl(security);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task PreserveExisting_republishes_the_inherited_target_dacl_on_the_first_write()
    {
        if (!OperatingSystem.IsWindows()) return;

        var parent = CreateInheritedParent("first-write");
        var target = Path.Combine(parent, "concept.md");
        await File.WriteAllTextAsync(target, "original\n");
        var before = GetWindowsDacl(target);
        AssertInheritedDacl(target);

        await AtomicFile.WriteAsync(
            target,
            Text("published\n"),
            AtomicFilePermissions.PreserveExisting);

        Assert.Equal("published\n", await File.ReadAllTextAsync(target));
        AssertEquivalentDacl(before, GetWindowsDacl(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(parent, ".*.staging-*"));
    }

    [Fact]
    public async Task PreserveExisting_repeated_writes_keep_the_inherited_dacl_stable()
    {
        if (!OperatingSystem.IsWindows()) return;

        var parent = CreateInheritedParent("repeat");
        var target = Path.Combine(parent, "store.js");
        await File.WriteAllTextAsync(target, "original\n");
        var before = GetWindowsDacl(target);

        for (var write = 1; write <= 3; write++)
        {
            await AtomicFile.WriteAsync(
                target,
                Text($"write {write}\n"),
                AtomicFilePermissions.PreserveExisting);
            Assert.Equal($"write {write}\n", await File.ReadAllTextAsync(target));
            AssertEquivalentDacl(before, GetWindowsDacl(target));
            Assert.Empty(Directory.EnumerateFileSystemEntries(parent, ".*.staging-*"));
        }
    }

    [Fact]
    public async Task Failed_publication_rolls_back_the_original_dacl_and_leaves_no_staging()
    {
        if (!OperatingSystem.IsWindows()) return;

        var parent = CreateInheritedParent("rollback");
        var target = Path.Combine(parent, "todo.test.js");
        await File.WriteAllTextAsync(target, "original\n");
        var before = GetWindowsDacl(target);
        var primary = new IOException("synthetic post-syscall pre-receipt failure");

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published\n"),
            AtomicFilePermissions.PreserveExisting,
            new AtomicFileTestHooks
            {
                AfterPublicationSyscallBeforeReceipt = (_, _) => throw primary,
            }).AsTask());

        Assert.Same(primary, failure.InnerException);
        Assert.False(failure.Data.Contains("Longe.LocalStorage.ReplaceRollbackFailure"));
        Assert.False(failure.Data.Contains("Longe.LocalStorage.StagingCleanupFailure"));
        Assert.Equal("original\n", await File.ReadAllTextAsync(target));
        AssertEquivalentDacl(before, GetWindowsDacl(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(parent, ".*.staging-*"));
    }

    [Fact]
    public async Task PreserveExisting_still_rejects_a_planted_competitor_in_the_replace_gap()
    {
        if (!OperatingSystem.IsWindows()) return;

        var parent = CreateInheritedParent("competitor");
        var target = Path.Combine(parent, "cli.js");
        await File.WriteAllTextAsync(target, "original\n");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        var replaceFailure = new UnauthorizedAccessException("synthetic replace access failure");
        string? winnerDacl = null;

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published\n"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(expectedIdentity),
            new AtomicFileTestHooks
            {
                BeforeReplaceOperation = (_, destination) =>
                {
                    winnerDacl = AddWorldReadAndGetDacl(destination);
                    throw replaceFailure;
                },
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.Same(replaceFailure, failure.InnerException);
        Assert.NotNull(winnerDacl);
        AssertEquivalentDacl(winnerDacl, GetWindowsDacl(target));
        Assert.Equal("original\n", await File.ReadAllTextAsync(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(parent, ".*.staging-*"));
    }

    [Fact]
    public async Task PreserveExisting_refuses_a_target_swapped_after_publication_and_keeps_the_original()
    {
        if (!OperatingSystem.IsWindows()) return;

        var parent = CreateInheritedParent("intruder");
        var target = Path.Combine(parent, "share.js");
        await File.WriteAllTextAsync(target, "original\n");

        // 发布后 target 被换成另一个 entry：DACL 写回不能作用在不是本次发布产物的对象上。
        // 必须 fail closed（不静默接受闯入者），同时不丢掉用户原内容（保留在 displaced 备份里）。
        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published\n"),
            AtomicFilePermissions.PreserveExisting,
            new AtomicFileTestHooks
            {
                AfterPublicationSyscallBeforeReceipt = (_, destination) =>
                {
                    var replacement = destination + ".replacement";
                    OwnerOnlyTestFile.WriteAllText(replacement, "intruder");
                    File.Move(replacement, destination, overwrite: true);
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal("intruder", await File.ReadAllTextAsync(target));
        var staging = Assert.Single(Directory.EnumerateDirectories(parent, ".*.staging-*"));
        Assert.Equal("original\n", await File.ReadAllTextAsync(Path.Combine(staging, "displaced")));
        Assert.IsAssignableFrom<Exception>(failure.Data["Longe.LocalStorage.ReplaceRollbackFailure"]);
    }

    private string CreateInheritedParent(string name)
    {
        var parent = Path.Combine(_root, name);
        Directory.CreateDirectory(parent);
        // 模拟用户仓库：非受保护、带可继承的 SYSTEM/Administrators/当前用户 ACE。
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        foreach (var principal in new[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            WindowsIdentity.GetCurrent().User!,
        })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                principal,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        new DirectoryInfo(parent).SetAccessControl(security);
        return parent;
    }

    private static void AssertInheritedDacl(string path)
    {
        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        Assert.False(security.AreAccessRulesProtected);
        var principals = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow)
            .Select(rule => ((SecurityIdentifier)rule.IdentityReference).Value)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value, principals);
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value, principals);
        Assert.Contains(WindowsIdentity.GetCurrent().User!.Value, principals);
    }

    private static void AssertEquivalentDacl(string expected, string actual)
        => Assert.True(
            WindowsPathSecurity.HaveEquivalentPermissions(expected, actual),
            $"expected DACL {expected} but observed {actual}");

    private static Func<FileStream, CancellationToken, ValueTask> Text(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return async (stream, cancellation) =>
            await stream.WriteAsync(bytes, cancellation).ConfigureAwait(false);
    }

    private static string AddWorldReadAndGetDacl(string path)
    {
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read,
            AccessControlType.Allow));
        info.SetAccessControl(security);
        return GetWindowsDacl(path);
    }

    private static string GetWindowsDacl(string path)
        => new FileInfo(path).GetAccessControl(AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
}
#pragma warning restore CA1416
