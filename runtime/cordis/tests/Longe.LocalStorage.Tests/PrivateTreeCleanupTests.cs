namespace Longe.LocalStorage.Tests;

public sealed class PrivateTreeCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "longe-tree-cleanup-" + Guid.NewGuid().ToString("N"));
    public PrivateTreeCleanupTests() => OwnerOnlyPath.EnsureDirectory(_root);
    [Fact]
    public void Cleanup_removes_only_the_exact_private_tree()
    {
        var path = Path.Combine(_root, "stage"); OwnerOnlyPath.EnsureDirectory(Path.Combine(path, "nested"));
        OwnerOnlyTestFile.WriteAllText(Path.Combine(path, "nested", "blob"), "bytes");
        var identity = OwnerOnlyPath.CaptureDirectory(path);
        OwnerOnlyPath.DeletePrivateTree(path, identity);
        Assert.False(Directory.Exists(path));
        Assert.True(Directory.Exists(_root));
    }
    [Fact]
    public void Replacement_root_and_linked_children_fail_before_deleting_unrelated_data()
    {
        var path = Path.Combine(_root, "stage"); OwnerOnlyPath.EnsureDirectory(path);
        var identity = OwnerOnlyPath.CaptureDirectory(path);
        Directory.Move(path, Path.Combine(_root, "old")); OwnerOnlyPath.EnsureDirectory(path);
        OwnerOnlyTestFile.WriteAllText(Path.Combine(path, "winner"), "keep");
        Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.DeletePrivateTree(path, identity));
        Assert.True(File.Exists(Path.Combine(path, "winner")));
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_root, "external"); OwnerOnlyTestFile.WriteAllText(target, "keep external");
        File.CreateSymbolicLink(Path.Combine(path, "link"), target);
        Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.DeletePrivateTree(path, OwnerOnlyPath.CaptureDirectory(path)));
        Assert.True(File.Exists(target)); Assert.True(File.Exists(Path.Combine(path, "winner")));
    }
    public void Dispose() => Directory.Delete(_root, true);
}
