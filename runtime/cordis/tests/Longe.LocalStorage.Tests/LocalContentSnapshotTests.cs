using System.Text;

namespace Longe.LocalStorage.Tests;

public sealed class LocalContentSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "longe-content", Guid.NewGuid().ToString("N"));
    public LocalContentSnapshotTests() => OwnerOnlyPath.EnsureDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Snapshot_keeps_body_and_resources_after_source_update()
    {
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(_root, "SKILL.md"), "old body");
        OwnerOnlyPath.EnsureDirectory(Path.Combine(_root, "references"));
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(_root, "references", "guide.md"), "old guide");
        var first = await LocalContentSnapshot.CaptureDirectoryAsync(_root);
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(_root, "references", "guide.md"), "new guide");
        var second = await LocalContentSnapshot.CaptureDirectoryAsync(_root);
        Assert.Equal("old body", first.ReadText("SKILL.md"));
        Assert.Equal("old guide", first.ReadText("references/guide.md"));
        Assert.Equal("new guide", second.ReadText("references/guide.md"));
        Assert.NotEqual(first.Digest, second.Digest);
        var changed = first.ReadBytes("SKILL.md");
        changed[0] = 0;
        Assert.Equal("old body", first.ReadText("SKILL.md"));
    }

    [Fact]
    public void Digest_binds_names_and_contents_and_is_independent_of_enumeration_order()
    {
        KeyValuePair<string, byte[]> a = new("a", [1, 2]);
        KeyValuePair<string, byte[]> b = new("b", [3]);
        var first = LocalContentSnapshot.FromFiles([a, b]);
        Assert.Equal(first.Digest, LocalContentSnapshot.FromFiles([b, a]).Digest);
        Assert.NotEqual(first.Digest, LocalContentSnapshot.FromFiles([new("c", [1, 2]), b]).Digest);
        Assert.NotEqual(first.Digest, LocalContentSnapshot.FromFiles([new("a", [1]), new("b", [2, 3])]).Digest);
        a.Value[0] = 9;
        Assert.Equal(new byte[] { 1, 2 }, first.ReadBytes("a"));
    }

    [Theory]
    [InlineData("../secret")]
    [InlineData("references/../../secret")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\secret")]
    [InlineData("refs\\secret")]
    public void Resource_paths_cannot_escape_or_use_platform_aliases(string path)
    {
        var snapshot = LocalContentSnapshot.FromFiles([new("SKILL.md", Encoding.UTF8.GetBytes("body"))]);
        Assert.Throws<ArgumentException>(() => snapshot.ReadBytes(path));
        Assert.Throws<ArgumentException>(() => LocalContentSnapshot.FromFiles([new(path, [1])]));
    }

    [Fact]
    public async Task Linked_resources_are_rejected_and_git_metadata_is_excluded()
    {
        OwnerOnlyPath.EnsureDirectory(Path.Combine(_root, ".git"));
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(_root, ".git", "config"), "not content");
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(_root, "SKILL.md"), "body");
        Assert.Equal(["SKILL.md"], (await LocalContentSnapshot.CaptureDirectoryAsync(_root)).Paths);
        File.CreateSymbolicLink(Path.Combine(_root, "link.md"), Path.Combine(_root, "SKILL.md"));
        await Assert.ThrowsAsync<LocalPathSecurityException>(async () => await LocalContentSnapshot.CaptureDirectoryAsync(_root));
    }

    [Fact]
    public void Case_collisions_and_oversized_files_fail_before_publication()
    {
        Assert.Throws<ArgumentException>(() => LocalContentSnapshot.FromFiles([new("a.md", [1]), new("A.md", [2])]));
        Assert.Throws<InvalidDataException>(() => LocalContentSnapshot.FromFiles([new("huge", new byte[8 * 1024 * 1024 + 1])]));
    }

    [Fact]
    public async Task Cancelled_capture_never_returns_a_partial_snapshot()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await LocalContentSnapshot.CaptureDirectoryAsync(_root, cancellation.Token));
    }

    [Fact]
    public async Task Empty_directories_also_count_toward_the_traversal_budget()
    {
        for (var index = 0; index < 1025; index++) OwnerOnlyPath.EnsureDirectory(Path.Combine(_root, "d" + index));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await LocalContentSnapshot.CaptureDirectoryAsync(_root));
    }

    [Fact]
    public async Task Updating_an_already_read_file_cannot_produce_a_mixed_revision()
    {
        var body = Path.Combine(_root, "SKILL.md");
        var resource = Path.Combine(_root, "guide.md");
        await OwnerOnlyTestFile.WriteAllTextAsync(body, "old body");
        await OwnerOnlyTestFile.WriteAllTextAsync(resource, "old guide");
        await Assert.ThrowsAsync<IOException>(async () => await LocalContentSnapshot.CaptureDirectoryAsync(_root, default, file =>
        {
            if (file != body) return;
            OwnerOnlyTestFile.WriteAllText(body, "new body");
            OwnerOnlyTestFile.WriteAllText(resource, "new guide");
        }));
    }

    [Fact]
    public async Task Adding_to_an_already_visited_directory_is_detected_at_the_final_tree_check()
    {
        var earlier = Path.Combine(_root, "a");
        OwnerOnlyPath.EnsureDirectory(earlier);
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(earlier, "old.md"), "old");
        var later = Path.Combine(_root, "z.md");
        await OwnerOnlyTestFile.WriteAllTextAsync(later, "later");
        await Assert.ThrowsAsync<IOException>(async () => await LocalContentSnapshot.CaptureDirectoryAsync(_root, default, file =>
        {
            if (file == later) OwnerOnlyTestFile.WriteAllText(Path.Combine(earlier, "new.md"), "new");
        }));
    }

    [Fact]
    public async Task Pruned_directory_never_traverses_links_or_contents()
    {
        // pnpm 布局：node_modules 里全是链接；命中 prune 的目录连安全检查都不应到达。
        var nodeModules = Path.Combine(_root, "node_modules");
        OwnerOnlyPath.EnsureDirectory(Path.Combine(nodeModules, ".pnpm", "pkg", "node_modules"));
        File.CreateSymbolicLink(
            Path.Combine(nodeModules, ".pnpm", "pkg", "node_modules", "linkpkg"),
            Path.Combine("..", "..", "realpkg"));
        File.CreateSymbolicLink(
            Path.Combine(nodeModules, "linked-bin"), Path.Combine(_root, "SKILL.md"));
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(_root, "SKILL.md"), "body");
        OwnerOnlyPath.EnsureDirectory(Path.Combine(_root, "src"));
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(_root, "src", "main.cs"), "//");

        var snapshot = await LocalContentSnapshot.CaptureDirectoryAsync(
            _root, pruneDirectory: rel => rel == "node_modules");
        Assert.Equal(["SKILL.md", "src/main.cs"], snapshot.Paths.OrderBy(p => p));
    }

    [Fact]
    public async Task Pruned_subdirectory_and_its_links_are_skipped_at_any_depth()
    {
        var binDir = Path.Combine(_root, "src", "bin");
        OwnerOnlyPath.EnsureDirectory(binDir);
        File.CreateSymbolicLink(Path.Combine(binDir, "dep.dll"), Path.Combine("..", "dep.dll"));
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(_root, "src", "main.cs"), "//");

        var snapshot = await LocalContentSnapshot.CaptureDirectoryAsync(
            _root, pruneDirectory: rel => rel == "src/bin");
        Assert.Equal(["src/main.cs"], snapshot.Paths);
    }

    [Fact]
    public async Task Link_outside_pruned_directory_is_still_rejected()
    {
        var nodeModules = Path.Combine(_root, "node_modules");
        OwnerOnlyPath.EnsureDirectory(nodeModules);
        File.CreateSymbolicLink(Path.Combine(nodeModules, "inner"), Path.Combine(_root, "SKILL.md"));
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(_root, "SKILL.md"), "body");
        // 非 prune 目录里的链接仍 fail closed。
        File.CreateSymbolicLink(Path.Combine(_root, "link.md"), Path.Combine(_root, "SKILL.md"));

        await Assert.ThrowsAsync<LocalPathSecurityException>(async () =>
            await LocalContentSnapshot.CaptureDirectoryAsync(
                _root, pruneDirectory: rel => rel == "node_modules"));
    }

    [Fact]
    public async Task Pruned_directory_that_is_itself_a_link_is_still_rejected()
    {
        // prune 判定在 PathSecurity.Inspect 之后：被裁剪目录本身是链接 = 拒绝，不静默跳过。
        var realDir = Path.Combine(Path.GetTempPath(), "longe-content-real-" + Guid.NewGuid().ToString("N"));
        OwnerOnlyPath.EnsureDirectory(realDir);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "node_modules"), realDir);
            await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(_root, "SKILL.md"), "body");
            await Assert.ThrowsAsync<LocalPathSecurityException>(async () =>
                await LocalContentSnapshot.CaptureDirectoryAsync(
                    _root, pruneDirectory: rel => rel == "node_modules"));
        }
        finally
        {
            Directory.Delete(realDir, recursive: true);
        }
    }

    [Fact]
    public async Task Root_link_is_rejected_regardless_of_prune_predicate()
    {
        var realDir = Path.Combine(Path.GetTempPath(), "longe-content-real-" + Guid.NewGuid().ToString("N"));
        OwnerOnlyPath.EnsureDirectory(realDir);
        var linkedRoot = Path.Combine(Path.GetTempPath(), "longe-content-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateSymbolicLink(linkedRoot, realDir);
        try
        {
            await Assert.ThrowsAsync<LocalPathSecurityException>(async () =>
                await LocalContentSnapshot.CaptureDirectoryAsync(
                    linkedRoot, pruneDirectory: _ => true));
        }
        finally
        {
            Directory.Delete(linkedRoot);
            Directory.Delete(realDir, recursive: true);
        }
    }
}
