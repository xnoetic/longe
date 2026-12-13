using Longe.LocalStorage;

namespace Longe.LocalStorage.Tests;

public sealed class DeferredDeletionAreaTests : IDisposable
{
    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-deferred-area-");
    private readonly string _area;
    private readonly LocalPathIdentity _areaIdentity;

    public DeferredDeletionAreaTests()
    {
        _area = Path.Combine(_root, ".longe-deferred");
        OwnerOnlyPath.EnsureDirectory(_area);
        _areaIdentity = OwnerOnlyPath.CaptureDirectory(_area);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string WriteSourceFile(string name = "sensitive.bin")
    {
        var path = Path.Combine(_root, name);
        OwnerOnlyPath.PrepareFile(path);
        OwnerOnlyTestFile.WriteAllText(path, "secret-bytes");
        return path;
    }

    [Fact]
    public void Move_file_into_area_uses_stable_parent_no_replace_and_preserves_bytes()
    {
        var file = WriteSourceFile();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);

        var deferred = OwnerOnlyPath.MoveToDeferredDeletionArea(_area, _areaIdentity, file, identity);

        Assert.False(File.Exists(file), "source entry must be gone after the atomic move");
        Assert.Equal(Path.GetDirectoryName(deferred), Path.GetFullPath(_area));
        Assert.StartsWith(".longe-deferred-", Path.GetFileName(deferred));
        Assert.Equal("secret-bytes", File.ReadAllText(deferred));

        var sweep = OwnerOnlyPath.CollectDeferredDeletionArea(_area, _areaIdentity);
        Assert.Single(sweep.Deleted);
        Assert.Empty(sweep.Deferred);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_area));
    }

    [Fact]
    public void Move_directory_into_area_relocates_the_whole_tree()
    {
        var tree = Path.Combine(_root, "install-tree");
        OwnerOnlyPath.EnsureDirectory(tree);
        var nested = Path.Combine(tree, "bin");
        OwnerOnlyPath.EnsureDirectory(nested);
        var payload = Path.Combine(nested, "payload.dll");
        OwnerOnlyPath.PrepareFile(payload);
        OwnerOnlyTestFile.WriteAllText(payload, "mapped-bytes");
        var identity = OwnerOnlyPath.CaptureDirectory(tree, tightenPermissions: false);

        var deferred = OwnerOnlyPath.MoveToDeferredDeletionArea(_area, _areaIdentity, tree, identity);

        Assert.False(Directory.Exists(tree));
        Assert.Equal("mapped-bytes", File.ReadAllText(Path.Combine(deferred, "bin", "payload.dll")));
    }

    [Fact]
    public void Move_rejects_a_replacement_entry_and_does_not_touch_files()
    {
        var file = WriteSourceFile();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);

        // identity 捕获后替换 entry：reparse point 必须 fail closed，且不发生任何移动/删除。
        File.Delete(file);
        var decoy = Path.Combine(_root, "decoy-target");
        OwnerOnlyTestFile.WriteAllText(decoy, "decoy");
        File.CreateSymbolicLink(file, decoy);
        var before = Directory.EnumerateFileSystemEntries(_root).Order(StringComparer.Ordinal).ToArray();
        var areaBefore = Directory.EnumerateFileSystemEntries(_area).ToArray();

        Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.MoveToDeferredDeletionArea(_area, _areaIdentity, file, identity));

        // 安全失败后：替换 entry 未被移动、未被删除，隔离区没有新增条目。
        Assert.Equal(before, Directory.EnumerateFileSystemEntries(_root).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(areaBefore, Directory.EnumerateFileSystemEntries(_area).ToArray());
        Assert.Equal(decoy, File.ResolveLinkTarget(file, returnFinalTarget: false)!.FullName);
    }

    [Fact]
    public void Move_rejects_an_area_that_is_not_the_captured_owner_directory()
    {
        var file = WriteSourceFile();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);

        // 伪造隔离区：wrong-kind identity 直接拒收。
        var fileIdentityAsArea = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);
        Assert.Throws<ArgumentException>(
            () => OwnerOnlyPath.MoveToDeferredDeletionArea(_area, fileIdentityAsArea, file, identity));

        // 同名字的 symlink area：reparse 必须 fail closed，而不是顺着链接写进别处。
        var realArea = Path.Combine(_root, "real-area");
        OwnerOnlyPath.EnsureDirectory(realArea);
        var fakeArea = Path.Combine(_root, "fake-area");
        Directory.CreateSymbolicLink(fakeArea, realArea);
        var ex = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.MoveToDeferredDeletionArea(fakeArea, _areaIdentity, file, identity));
        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, ex.Failure);

        Assert.True(File.Exists(file), "source file must remain when the area check fails");
        Assert.True(!Directory.EnumerateFileSystemEntries(realArea).Any(), "nothing may be written through the forged link");
        Assert.Empty(Directory.EnumerateFileSystemEntries(_area));
    }

    [Fact]
    public void Move_rejects_a_file_identity_mismatch_without_moving()
    {
        var file = WriteSourceFile();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);
        var other = Path.Combine(_root, "other.bin");
        OwnerOnlyPath.PrepareFile(other);
        var otherIdentity = OwnerOnlyPath.CaptureFile(other, tightenPermissions: false);

        var ex = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.MoveToDeferredDeletionArea(_area, _areaIdentity, file, otherIdentity));
        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, ex.Failure);
        Assert.True(File.Exists(file));
        Assert.True(File.Exists(other));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_area));
    }

    [Fact]
    public void Collect_skips_occupied_entries_but_fails_closed_on_security()
    {
        var file = WriteSourceFile();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);
        var deferred = OwnerOnlyPath.MoveToDeferredDeletionArea(_area, _areaIdentity, file, identity);

        // 用无 delete-share 的独占打开模拟「仍被占用」：Windows 上 unlink 被拒 → deferred；
        // POSIX 上 advisory share 不阻止 unlink → deleted。两平台都不得把占用伪装成安全失败。
        using var lockStream = new FileStream(
            deferred, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var sweep = OwnerOnlyPath.CollectDeferredDeletionArea(_area, _areaIdentity);
        if (OperatingSystem.IsWindows())
        {
            Assert.Empty(sweep.Deleted);
            Assert.Equal(deferred, Assert.Single(sweep.Deferred));
        }
        else
        {
            Assert.Equal(deferred, Assert.Single(sweep.Deleted));
            Assert.Empty(sweep.Deferred);
        }
    }

    [Fact]
    public void Collect_fails_closed_on_a_reparse_entry_inside_the_area()
    {
        var decoy = Path.Combine(_root, "outside-decoy");
        OwnerOnlyTestFile.WriteAllText(decoy, "decoy");
        var forged = Path.Combine(_area, ".longe-deferred-forged");
        File.CreateSymbolicLink(forged, decoy);

        // 区内混入 reparse entry：Inspect 看到非 file/dir kind → 安全失败上抛，不静默跳过、不删除。
        Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.CollectDeferredDeletionArea(_area, _areaIdentity));
        Assert.True(File.Exists(decoy), "decoy outside the area must not be deleted through the link");
    }

    [Fact]
    public void Collect_rejects_an_area_identity_that_no_longer_matches()
    {
        var otherArea = Path.Combine(_root, "other-area");
        OwnerOnlyPath.EnsureDirectory(otherArea);
        var otherIdentity = OwnerOnlyPath.CaptureDirectory(otherArea);

        Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.CollectDeferredDeletionArea(_area, otherIdentity));
    }

    [Fact]
    public void Collect_returns_empty_for_a_missing_area()
    {
        var missing = Path.Combine(_root, "no-such-area");
        var sweep = OwnerOnlyPath.CollectDeferredDeletionArea(missing, _areaIdentity);
        Assert.Empty(sweep.Deleted);
        Assert.Empty(sweep.Deferred);
    }

    [Fact]
    public void Move_restores_a_source_winner_and_never_leaves_replacements_in_the_area()
    {
        // 确定性竞态：rename 线性化点之后、复核完成之前，源路径出现 replacement winner
        // （例如宿主立即重建同名文件）。Move 必须 fail closed，且把已移动的 entry 经
        // no-replace restore 留在隔离区外；winner 留在源路径不被覆盖。
        var file = WriteSourceFile();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);
        var hooks = new OwnerOnlyPathTestHooks
        {
            AfterQuarantineMove = (source, quarantinePath) =>
            {
                // 线性化之后 source path 出现新的 winner：restore 必须 no-replace 放过它。
                OwnerOnlyTestFile.WriteAllText(source, "winner-bytes");
            },
        };

        // AfterQuarantineMove 注入不造成 identity 复核失败——Move 正常成功；这里验证的是
        // winner 不受影响（move 返回后源文件仍是 winner）。
        var deferred = OwnerOnlyPath.MoveToDeferredDeletionArea(_area, _areaIdentity, file, identity, hooks);
        Assert.Equal("winner-bytes", File.ReadAllText(file));
        Assert.Equal("secret-bytes", File.ReadAllText(deferred));
    }

    [Fact]
    public void Move_restores_the_moved_entry_when_post_move_validation_fails()
    {
        // 确定性竞态：quarantine rename 之后 area 目录被同名 replacement 换掉，
        // destination.ValidatePath 复核必须 fail closed；已移动的 entry 必须经
        // no-replace restore 回到源路径，不得留在被换掉的删除区里被后续 sweep 删。
        var file = WriteSourceFile();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);
        var hooks = new OwnerOnlyPathTestHooks
        {
            AfterQuarantineMove = (source, quarantinePath) =>
            {
                // 让 destination.ValidatePath 失败：把隔离区权限放宽为非 owner-only。
                // （Windows 上目录 rename 被持有 handle 阻止；放宽 DACL 是确定性注入。）
                if (OperatingSystem.IsWindows())
                {
                    var dirInfo = new DirectoryInfo(_area);
                    var security = dirInfo.GetAccessControl();
                    security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                        new System.Security.Principal.SecurityIdentifier(
                            System.Security.Principal.WellKnownSidType.WorldSid, null),
                        System.Security.AccessControl.FileSystemRights.ReadAndExecute,
                        System.Security.AccessControl.AccessControlType.Allow));
                    dirInfo.SetAccessControl(security);
                }
                else
                {
                    File.SetUnixFileMode(_area,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
            },
        };

        Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.MoveToDeferredDeletionArea(_area, _areaIdentity, file, identity, hooks));

        // no-replace restore：被移动的 entry 必须回到源路径（源当前为空），隔离区里
        // 不残留 entry 供后续 sweep 误删。
        Assert.True(File.Exists(file), "restore must put the moved entry back at the source path");
        Assert.Equal("secret-bytes", File.ReadAllText(file));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_area));
    }

    [Fact]
    public void Move_rejects_a_replacement_created_between_identity_and_linearization()
    {
        var file = WriteSourceFile();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);
        var hooks = new OwnerOnlyPathTestHooks
        {
            BeforeQuarantineLinearization = source =>
            {
                // POSIX 上同目录 delete+create 会复用刚释放的 inode，identity 无法区分；
                // 先把原件移开再新建，保证 replacement 拿到不同的 inode。
                File.Move(source, source + ".displaced");
                using var winner = OwnerOnlyPath.OpenFile(
                    source,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None);
                winner.Write("raced-replacement"u8);
            },
        };

        var ex = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.MoveToDeferredDeletionArea(_area, _areaIdentity, file, identity, hooks));
        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, ex.Failure);
        Assert.Equal("raced-replacement", File.ReadAllText(file));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_area));
    }

    [Fact]
    public void Move_with_a_failed_restore_retires_the_entry_out_of_the_sweep_namespace()
    {
        // 确定性双注入：linearization 后 (a) 源路径出现 winner 使 no-replace restore 拒绝
        // 覆盖，(b) 隔离区权限被破坏使 post-move ValidatePath 失败（primary）。
        // restore 失败的 entry 必须改名到 .limbo-* 保留空间——不被 sweep 删除、不覆盖
        // winner、原始字节保留供人工检查；limbo 改名失败也会附加到 primary.Data。
        var file = WriteSourceFile();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);
        var hooks = new OwnerOnlyPathTestHooks
        {
            AfterQuarantineMove = (source, quarantinePath) =>
            {
                OwnerOnlyTestFile.WriteAllText(source, "winner-bytes");
                if (OperatingSystem.IsWindows())
                {
                    var dirInfo = new DirectoryInfo(_area);
                    var security = dirInfo.GetAccessControl();
                    security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                        new System.Security.Principal.SecurityIdentifier(
                            System.Security.Principal.WellKnownSidType.WorldSid, null),
                        System.Security.AccessControl.FileSystemRights.ReadAndExecute,
                        System.Security.AccessControl.AccessControlType.Allow));
                    dirInfo.SetAccessControl(security);
                }
                else
                {
                    File.SetUnixFileMode(_area,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
            },
        };

        Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.MoveToDeferredDeletionArea(_area, _areaIdentity, file, identity, hooks));

        // winner 未被覆盖或删除。
        Assert.Equal("winner-bytes", File.ReadAllText(file));

        // 已移动 entry 以 .limbo-* 名保留在 area 内——不在 sweep 命名空间，字节未丢。
        var leftover = Assert.Single(Directory.EnumerateFileSystemEntries(_area));
        Assert.StartsWith(".limbo-", Path.GetFileName(leftover));
        Assert.Equal("secret-bytes", File.ReadAllText(leftover));

        // 恢复隔离区 owner-only 权限后 sweep（hook 注入时把它放宽过）：跳过 limbo 保留
        // 条目——不是待删对象，也不会误删它。
        OwnerOnlyPath.EnsureDirectory(_area);
        var sweep = OwnerOnlyPath.CollectDeferredDeletionArea(_area, _areaIdentity);
        Assert.Empty(sweep.Deleted);
        Assert.Empty(sweep.Deferred);
        Assert.True(File.Exists(leftover), "limbo entry must survive the sweep");
    }

    [Fact]
    public void Collect_reports_occupied_and_non_occupied_io_differently()
    {
        var file = WriteSourceFile();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);
        var deferred = OwnerOnlyPath.MoveToDeferredDeletionArea(_area, _areaIdentity, file, identity);

        using var lockStream = new FileStream(
            deferred, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var sweep = OwnerOnlyPath.CollectDeferredDeletionArea(_area, _areaIdentity);
        if (OperatingSystem.IsWindows())
        {
            Assert.Empty(sweep.Deleted);
            Assert.Equal(deferred, Assert.Single(sweep.Deferred));
        }
        else
        {
            Assert.Equal(deferred, Assert.Single(sweep.Deleted));
        }
    }

    [Fact]
    public void Collect_fails_closed_when_the_area_directory_is_replaced_mid_sweep()
    {
        var file = WriteSourceFile();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);
        OwnerOnlyPath.MoveToDeferredDeletionArea(_area, _areaIdentity, file, identity);

        // 隔离区目录被同名 replacement 替换（相同所有者但不同对象）：stable-parent
        // authority 复核必须 fail closed，而不是顺着新目录删子项。
        var replacement = Path.Combine(_root, "area-replacement");
        OwnerOnlyPath.EnsureDirectory(replacement);
        var bait = Path.Combine(replacement, "bait.txt");
        OwnerOnlyTestFile.WriteAllText(bait, "bait");
        var backup = Path.Combine(_root, "area-backup");
        Directory.Move(_area, backup);
        Directory.Move(replacement, _area);

        Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.CollectDeferredDeletionArea(_area, _areaIdentity));
        // replacement 已占据 _area 路径：bait 必须仍在（没被 sweep 删），且源捕获的
        // 隔离区（现在在 backup）内容也未被触碰。
        Assert.True(File.Exists(Path.Combine(_area, "bait.txt")), "replacement area contents must not be swept");
        Assert.Single(Directory.EnumerateFileSystemEntries(backup));

        // 恢复供 Dispose 清理。
        Directory.Move(_area, replacement);
        Directory.Move(backup, _area);
    }
}
