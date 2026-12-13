using Xunit.Abstractions;

namespace Longe.LocalStorage.Tests;

public sealed class OwnerOnlyDirectoryLeaseTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = CreateRoot();

    [Fact]
    public void Lease_binds_the_exact_directory_and_release_allows_identity_bound_cleanup()
    {
        var path = Private("leaf");
        var identity = OwnerOnlyPath.CaptureDirectory(path);

        var lease = OwnerOnlyPath.OpenDirectoryLease(path, identity);
        Assert.Equal(Path.GetFullPath(path), lease.Path);
        Assert.Same(identity, lease.Identity);
        lease.Validate();
        lease.Dispose();
        lease.Dispose();
        Assert.Throws<ObjectDisposedException>(lease.Validate);

        OwnerOnlyPath.DeletePrivateTree(path, identity);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void Replaced_directory_fails_closed_before_any_handle_is_kept()
    {
        var path = Private("leaf");
        var identity = OwnerOnlyPath.CaptureDirectory(path);
        Directory.Move(path, Path.Combine(_root, "moved"));
        OwnerOnlyPath.EnsureDirectory(path);

        var error = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.OpenDirectoryLease(path, identity));
        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, error.Failure);
        Directory.Move(path, Path.Combine(_root, "replacement"));
    }

    [Fact]
    public void Link_in_place_of_the_directory_fails_closed()
    {
        var path = Private("leaf");
        var identity = OwnerOnlyPath.CaptureDirectory(path);
        var moved = Path.Combine(_root, "moved");
        Directory.Move(path, moved);
        try
        {
            Directory.CreateSymbolicLink(path, moved);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            output.WriteLine($"symlink creation unavailable on this Windows host: {ex.Message}");
            return;
        }

        Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.OpenDirectoryLease(path, identity));
    }

    [Fact]
    public void Directory_that_lost_owner_only_permissions_fails_closed()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Private("leaf");
        var identity = OwnerOnlyPath.CaptureDirectory(path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        var error = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.OpenDirectoryLease(path, identity));
        Assert.Equal(LocalPathSecurityFailure.Permissions, error.Failure);
    }

    [Fact]
    public void File_identity_is_rejected()
    {
        var file = Path.Combine(_root, "file");
        OwnerOnlyTestFile.WriteAllText(file, "x");
        Assert.Throws<ArgumentException>(() => OwnerOnlyPath.OpenDirectoryLease(file, OwnerOnlyPath.CaptureFile(file)));
    }

    [Fact]
    public void Held_leaf_cannot_be_renamed_or_deleted_on_windows_and_is_detected_on_posix()
    {
        var path = Private("leaf");
        var moved = Path.Combine(_root, "moved");
        var identity = OwnerOnlyPath.CaptureDirectory(path);
        using (var lease = OwnerOnlyPath.OpenDirectoryLease(path, identity))
        {
            if (OperatingSystem.IsWindows())
            {
                Assert.ThrowsAny<IOException>(() => Directory.Move(path, moved));
                Assert.ThrowsAny<IOException>(() => Directory.Delete(path));
                lease.Validate();
            }
            else
            {
                // POSIX 目录 fd 不阻止 rename(2)：lease 只把复核绑定到 exact inode。
                Directory.Move(path, moved);
                OwnerOnlyPath.EnsureDirectory(path);
                var error = Assert.Throws<LocalPathSecurityException>(lease.Validate);
                Assert.Equal(LocalPathSecurityFailure.IdentityChanged, error.Failure);
                Directory.Delete(path);
                Directory.Move(moved, path);

                // 换走又换回（ABA）复核不可检出：边界保留。
                lease.Validate();
            }
        }

        Directory.Move(path, moved);
        Directory.Move(moved, path);
        OwnerOnlyPath.DeletePrivateTree(path, identity);
    }

    [Fact]
    public void Held_lease_does_not_stop_same_user_rewrites_of_children()
    {
        var path = Private("leaf");
        var index = Path.Combine(path, "index");
        var identity = OwnerOnlyPath.CaptureDirectory(path);
        using var lease = OwnerOnlyPath.OpenDirectoryLease(path, identity);

        // git 的 index.lock + rename 模式在持有期间仍可进行（git 本身依赖这一点），同一用户也能改写子文件。
        for (var round = 0; round < 3; round++)
        {
            var lockPath = Path.Combine(path, "index.lock");
            File.WriteAllText(lockPath, $"round {round}");
            File.Move(lockPath, index, overwrite: true);
        }

        File.WriteAllText(index, "rewritten by the same user");
        Assert.Equal("rewritten by the same user", File.ReadAllText(index));
        File.Delete(index);
        lease.Validate();
    }

    [Fact]
    public void Ancestor_move_is_either_refused_or_detected_but_never_silently_accepted()
    {
        var parent = Private("parent");
        var path = Path.Combine(parent, "leaf");
        OwnerOnlyPath.EnsureDirectory(path);
        var identity = OwnerOnlyPath.CaptureDirectory(path);
        var movedParent = Path.Combine(_root, "parent-moved");
        using var lease = OwnerOnlyPath.OpenDirectoryLease(path, identity);

        bool moved;
        try
        {
            Directory.Move(parent, movedParent);
            moved = true;
        }
        catch (IOException ex)
        {
            moved = false;
            output.WriteLine($"ancestor move refused while the leaf lease was held: {ex.GetType().Name}: {ex.Message}");
        }

        output.WriteLine($"ancestor moved while leaf lease held: {moved} (OS: {Environment.OSVersion})");
        if (moved)
        {
            // 叶目录 lease 不钉住祖先路径：一旦祖先被换走，Validate 必须检出，而不能把它当整条路径的保证。
            OwnerOnlyPath.EnsureDirectory(path);
            Assert.Throws<LocalPathSecurityException>(lease.Validate);
        }
        else
        {
            lease.Validate();
        }
    }

    [Fact]
    public void Existing_delete_access_handle_makes_lease_fail_closed_on_windows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Private("leaf");
        var identity = OwnerOnlyPath.CaptureDirectory(path);
        using var parent = WindowsPathSecurity.LockDirectory(_root);
        using (WindowsPathSecurity.OpenEntryForRename(parent, "leaf", path))
        {
            Assert.Throws<LocalPathLeaseException>(() => OwnerOnlyPath.OpenDirectoryLease(path, identity));
        }

        using var lease = OwnerOnlyPath.OpenDirectoryLease(path, identity);
        lease.Validate();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "longe-dir-lease-" + Guid.NewGuid().ToString("N"));
        OwnerOnlyPath.EnsureDirectory(root);
        return root;
    }

    private string Private(string name)
    {
        var path = Path.Combine(_root, name);
        OwnerOnlyPath.EnsureDirectory(path);
        return path;
    }
}
