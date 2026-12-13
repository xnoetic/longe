namespace Longe.LocalStorage.Tests;

public sealed class LocalRealPathTests : IDisposable
{
    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-realpath-");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Paths_reached_through_symlinked_ancestors_share_one_identity()
    {
        var real = OwnerOnlyTestDirectory.Ensure(Path.Combine(_root, "real"));
        var first = Path.Combine(_root, "first-hop");
        var second = Path.Combine(_root, "second-hop");
        Directory.CreateSymbolicLink(first, real);
        Directory.CreateSymbolicLink(second, first);
        OwnerOnlyTestFile.WriteAllText(Path.Combine(real, "note.txt"), "hi");

        var identity = LocalRealPath.Canonicalize(Path.Combine(real, "note.txt"));

        Assert.Equal(identity, LocalRealPath.Canonicalize(Path.Combine(second, "note.txt")));
        Assert.Equal(identity, LocalRealPath.Canonicalize(Path.Combine(second, ".", "note.txt")));
        Assert.Equal(identity, LocalRealPath.Canonicalize(identity));
        if (OperatingSystem.IsMacOS() && _root.StartsWith("/var/", StringComparison.Ordinal))
        {
            // /var → /private/var 这类系统祖先链接同样解析到底。
            Assert.StartsWith("/private/var/", identity, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_missing_suffix_keeps_the_identity_stable_across_creation()
    {
        var real = OwnerOnlyTestDirectory.Ensure(Path.Combine(_root, "real"));
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, real);

        var before = LocalRealPath.Canonicalize(Path.Combine(alias, "sub", "file.txt"));
        OwnerOnlyTestDirectory.Ensure(Path.Combine(real, "sub"));
        OwnerOnlyTestFile.WriteAllText(Path.Combine(real, "sub", "file.txt"), "hi");

        Assert.Equal(Path.Combine(LocalRealPath.Canonicalize(real), "sub", "file.txt"), before);
        Assert.Equal(before, LocalRealPath.Canonicalize(Path.Combine(alias, "sub", "file.txt")));
    }

    [Fact]
    public void Case_insensitive_volumes_resolve_to_the_on_disk_spelling()
    {
        var file = Path.Combine(_root, "Note.txt");
        OwnerOnlyTestFile.WriteAllText(file, "hi");
        var alias = Path.Combine(_root, "NOTE.TXT");
        if (!File.Exists(alias)) return; // 大小写敏感卷：没有大小写别名可测。

        Assert.Equal(LocalRealPath.Canonicalize(file), LocalRealPath.Canonicalize(alias));
        Assert.EndsWith("Note.txt", LocalRealPath.Canonicalize(alias), StringComparison.Ordinal);
    }

    [Fact]
    public void A_path_through_a_regular_file_is_rejected_as_a_missing_directory()
    {
        var file = Path.Combine(_root, "afile");
        OwnerOnlyTestFile.WriteAllText(file, "file");

        Assert.Throws<DirectoryNotFoundException>(
            () => LocalRealPath.Canonicalize(Path.Combine(file, "child.txt")));
        Assert.Throws<DirectoryNotFoundException>(
            () => LocalRealPath.Canonicalize(Path.Combine(file, "missing", "child.txt")));
    }

    [Fact]
    public void Posix_parent_traversal_is_physical_and_cannot_cross_a_missing_directory()
    {
        if (OperatingSystem.IsWindows()) return;
        var physical = Path.GetDirectoryName(OwnerOnlyTestDirectory.Ensure(Path.Combine(_root, "physical", "nested")))!;
        var lexical = OwnerOnlyTestDirectory.Ensure(Path.Combine(_root, "lexical"));
        Directory.CreateSymbolicLink(Path.Combine(lexical, "link"), Path.Combine(physical, "nested"));

        Assert.Equal(
            Path.Combine(LocalRealPath.Canonicalize(physical), "created.txt"),
            LocalRealPath.Canonicalize(Path.Combine(lexical, "link", "..", "created.txt")));
        Assert.Throws<DirectoryNotFoundException>(
            () => LocalRealPath.Canonicalize(Path.Combine(_root, "missing", "deeper", "..", "created.txt")));
    }

    [Fact]
    public void Windows_parent_traversal_is_lexical()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Equal(
            Path.Combine(LocalRealPath.Canonicalize(_root), "missing", "created.txt"),
            LocalRealPath.Canonicalize(Path.Combine(_root, "missing", "deeper", "..", "created.txt")));
    }

    [Fact]
    public void A_symlink_cycle_fails_instead_of_resolving_as_missing()
    {
        var loop = Path.Combine(_root, "loop");
        File.CreateSymbolicLink(loop, loop);

        var error = Assert.ThrowsAny<IOException>(() => LocalRealPath.Canonicalize(Path.Combine(loop, "child")));

        Assert.IsNotType<DirectoryNotFoundException>(error);
    }

    [Fact]
    public void Unix_missing_search_permission_is_not_reported_as_missing()
    {
        if (OperatingSystem.IsWindows() || UnixPathSecurity.CurrentOwner == "0") return;
        var locked = OwnerOnlyTestDirectory.Ensure(Path.Combine(_root, "locked"));
        OwnerOnlyTestFile.WriteAllText(Path.Combine(locked, "inside.txt"), "x");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(
                () => LocalRealPath.Canonicalize(Path.Combine(locked, "inside.txt")));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void The_strict_form_resolves_existing_paths_to_the_same_identity()
    {
        var real = OwnerOnlyTestDirectory.Ensure(Path.Combine(_root, "real"));
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, real);
        OwnerOnlyTestFile.WriteAllText(Path.Combine(real, "note.txt"), "hi");

        Assert.Equal(
            LocalRealPath.Canonicalize(Path.Combine(real, "note.txt")),
            LocalRealPath.CanonicalizeExisting(Path.Combine(alias, "note.txt")));
        Assert.Equal(LocalRealPath.Canonicalize(real), LocalRealPath.CanonicalizeExisting(alias));
        if (!OperatingSystem.IsWindows())
        {
            // `..` 与宽松形态一样按物理父目录解析：alias/.. 是 real 的父目录。
            Assert.Equal(LocalRealPath.Canonicalize(_root), LocalRealPath.CanonicalizeExisting(Path.Combine(alias, "..")));
        }
    }

    [Fact]
    public void The_strict_form_reports_a_missing_target_instead_of_keeping_a_suffix()
    {
        var real = OwnerOnlyTestDirectory.Ensure(Path.Combine(_root, "real"));
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, real);
        var dangling = Path.Combine(_root, "dangling");
        File.CreateSymbolicLink(dangling, Path.Combine(_root, "gone"));
        var missing = Path.Combine(alias, "sub", "file.txt");

        var error = Assert.Throws<FileNotFoundException>(() => LocalRealPath.CanonicalizeExisting(missing));

        Assert.Equal(missing, error.FileName);
        Assert.Contains(missing, error.Message, StringComparison.Ordinal);
        Assert.Throws<FileNotFoundException>(() => LocalRealPath.CanonicalizeExisting(dangling));
    }

    [Fact]
    public void The_strict_form_keeps_non_missing_failures_distinct()
    {
        var file = Path.Combine(_root, "afile");
        OwnerOnlyTestFile.WriteAllText(file, "file");
        var loop = Path.Combine(_root, "loop");
        File.CreateSymbolicLink(loop, loop);

        // POSIX 报 ENOTDIR；Windows 把穿过普通文件的路径报为缺席（与宽松形态的判定前提一致）。
        var throughFile = Assert.ThrowsAny<IOException>(
            () => LocalRealPath.CanonicalizeExisting(Path.Combine(file, "child.txt")));
        Assert.IsType(
            OperatingSystem.IsWindows() ? typeof(FileNotFoundException) : typeof(DirectoryNotFoundException),
            throughFile);
        var cycle = Assert.ThrowsAny<IOException>(() => LocalRealPath.CanonicalizeExisting(loop));
        Assert.IsNotType<FileNotFoundException>(cycle);
        Assert.IsNotType<DirectoryNotFoundException>(cycle);
        if (OperatingSystem.IsWindows() || UnixPathSecurity.CurrentOwner == "0") return;

        var locked = OwnerOnlyTestDirectory.Ensure(Path.Combine(_root, "locked"));
        OwnerOnlyTestFile.WriteAllText(Path.Combine(locked, "inside.txt"), "x");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(
                () => LocalRealPath.CanonicalizeExisting(Path.Combine(locked, "inside.txt")));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData("/nul\0byte")]
    public void Relative_or_nul_paths_are_rejected(string path)
    {
        Assert.Throws<ArgumentException>(() => LocalRealPath.Canonicalize(path));
        Assert.Throws<ArgumentException>(() => LocalRealPath.CanonicalizeExisting(path));
    }
}
