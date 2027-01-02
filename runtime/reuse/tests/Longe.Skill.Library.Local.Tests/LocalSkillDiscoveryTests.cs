using System.Security.Cryptography;
using Longe.LocalStorage;
using Longe.Workspace;

namespace Longe.Skill.Library.Local.Tests;

public sealed class LocalSkillDiscoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skill-discovery-" + Guid.NewGuid().ToString("N"));
    public LocalSkillDiscoveryTests() => OwnerOnlyPath.EnsureDirectory(_root);
    private string DirectoryAt(string relative)
    {
        var directory = Path.Combine(_root, relative); OwnerOnlyPath.EnsureDirectory(directory); return directory;
    }
    private async Task<string> Skill(string relative, string text = "---\nname: Review\ndescription: Inspect changes\n---\nBody")
    {
        var directory = DirectoryAt(relative); await File.WriteAllTextAsync(Path.Combine(directory, "SKILL.md"), text); return directory;
    }

    [Fact]
    public async Task R11_Discovery_binds_the_raw_document_including_metadata_and_line_endings()
    {
        var root = DirectoryAt("skills");
        var source = await Skill("skills/example","---\r\nname: Demo\r\ndescription: First\r\n---\r\nText\r\n");
        var path = Path.Combine(source,"SKILL.md");
        async Task<DiscoveredSkill> Read() => Assert.Single((await LocalSkillDiscovery.ScanAsync([new("Test",root)])).Skills);
        var existing = await Read();
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path))),existing.DocumentDigest);
        await File.WriteAllTextAsync(path,"---\nname: Demo\ndescription: First\n---\nText\n");
        var after = await Read();
        Assert.Equal(existing.Identity,after.Identity);
        Assert.NotEqual(existing.DocumentDigest,after.DocumentDigest);
    }

    [Fact]
    public async Task Discovers_categories_and_system_skills_without_reading_nested_skill_examples_or_changing_permissions()
    {
        var root = DirectoryAt("skills");
        var skill = await Skill("skills/category/review");
        await Skill("skills/category/review/examples/ignored");
        await Skill("skills/.system/builtin");
        await Skill("skills/.git/ignored");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(skill, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        var mode = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(skill);
        var result = await LocalSkillDiscovery.ScanAsync([new("Codex", root)]);
        Assert.Equal(new[] { "builtin", "review" }, result.Skills.Select(item => item.Name).Order().ToArray());
        Assert.All(result.Skills, item => Assert.Equal("Inspect changes", item.Description));
        Assert.Empty(result.Issues);
        if (!OperatingSystem.IsWindows()) Assert.Equal(mode, File.GetUnixFileMode(skill));
    }

    [Fact]
    public async Task Resolves_install_links_and_deduplicates_paths_but_preserves_distinct_same_names()
    {
        if (OperatingSystem.IsWindows()) return; // Windows 链接权限由专门的 LocalStorage 用例覆盖。
        var a = DirectoryAt("a"); var b = DirectoryAt("b");
        var source = await Skill("a/review"); await Skill("b/review");
        Directory.CreateSymbolicLink(Path.Combine(b, "linked"), source);
        Directory.CreateSymbolicLink(Path.Combine(a, "cycle"), a);
        var result = await LocalSkillDiscovery.ScanAsync([new("Universal", a), new("Claude", b), new("Duplicate", a)]);
        Assert.Equal(2, result.Skills.Count);
        var shared = Assert.Single(result.Skills, item => item.Location == WorkspacePaths.CanonicalizeDirectory(source));
        Assert.Equal(new[] { "Claude", "Duplicate", "Universal" }, shared.Installations.Select(item => item.Provider).Order().ToArray());
        await using var library = new LocalSkillLibrary(DirectoryAt("library"));
        await File.WriteAllTextAsync(Path.Combine(source, "support.txt"), "complete directory");
        var imported = await library.ImportAsync(new(SkillSourceKind.Local, shared.Location), shared.Name, 0,
            new(SkillManagementChannel.AuthenticatedWeb, _root));
        Assert.Empty(imported.Activations);
        var entry = Assert.Single(imported.Entries);
        Assert.Equal(entry.Identity, shared.Identity);
        Assert.Equal("complete directory", (await library.ReadContentAsync(entry.Identity, entry.Current.Digest)).ReadText("support.txt"));
        Assert.True(File.Exists(Path.Combine(source, "support.txt")));
    }

    [Fact]
    public async Task Retains_logical_installation_paths_for_category_links_and_multiple_aliases()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = DirectoryAt("skills"); var collection = DirectoryAt("collection");
        var source = await Skill("collection/review");
        Directory.CreateSymbolicLink(Path.Combine(root, "category"), collection);
        Directory.CreateSymbolicLink(Path.Combine(root, "alias"), source);
        var result = await LocalSkillDiscovery.ScanAsync([new("Cindy", root)]);
        var skill = Assert.Single(result.Skills);
        Assert.Equal(WorkspacePaths.CanonicalizeDirectory(source), skill.Location);
        Assert.Equal(new[] { Path.Combine(root, "alias"), Path.Combine(root, "category", "review") }, skill.Installations.Select(item => item.Location).Order().ToArray());
    }

    [Fact]
    public async Task A_deeper_alias_does_not_prevent_scanning_a_later_shallow_category()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = DirectoryAt("skills"); var collection = DirectoryAt("collection");
        await Skill("collection/nested/review");
        DirectoryAt("skills/a/deep");
        Directory.CreateSymbolicLink(Path.Combine(root, "a", "deep", "alias"), collection);
        Directory.CreateSymbolicLink(Path.Combine(root, "z"), collection);
        var result = await LocalSkillDiscovery.ScanAsync([new("Test", root)]);
        Assert.Equal("review", Assert.Single(result.Skills).Name);
    }

    [Fact]
    public async Task Scan_stops_at_the_directory_entry_budget_and_reports_partial_results()
    {
        var root = DirectoryAt("skills");
        for (var index = 0; index < 4100; index++) await File.WriteAllTextAsync(Path.Combine(root, $"{index}.txt"), "");
        var result = await LocalSkillDiscovery.ScanAsync([new("Test", root)]);
        Assert.Empty(result.Skills); Assert.Single(result.Issues);
    }

    [Fact]
    public async Task Child_directories_are_not_double_counted_against_entry_budget()
    {
        var root = DirectoryAt("skills");
        for (var index = 0; index < 2100; index++)
        {
            Directory.CreateDirectory(Path.Combine(root, $"cat-{index:D4}"));
        }

        await Skill("skills/cat-2099/review");
        var result = await LocalSkillDiscovery.ScanAsync([new("Test", root)]);
        Assert.Equal("review", Assert.Single(result.Skills).Name);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task Reports_invalid_documents_and_broken_links_while_preserving_healthy_results()
    {
        var root = DirectoryAt("skills"); await Skill("skills/good");
        await Skill("skills/bad", "---\nname: [invalid\n---\nbody");
        if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(Path.Combine(root, "broken"), Path.Combine(_root, "missing-target"));
        var result = await LocalSkillDiscovery.ScanAsync([new("Test", root), new("Absent", Path.Combine(_root, "absent"))]);
        Assert.Equal("good", Assert.Single(result.Skills).Name);
        Assert.Contains(result.Issues, issue => issue.Location.EndsWith("bad", StringComparison.Ordinal));
        if (!OperatingSystem.IsWindows()) Assert.Contains(result.Issues, issue => issue.Location.EndsWith("broken", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Issues, issue => issue.Location.EndsWith("absent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Scan_honors_cancellation_and_does_not_follow_internal_document_links()
    {
        var root = DirectoryAt("skills"); var directory = DirectoryAt("skills/linked-document");
        var target = Path.Combine(_root, "outside.md"); await File.WriteAllTextAsync(target, "body");
        if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Path.Combine(directory, "SKILL.md"), target);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await LocalSkillDiscovery.ScanAsync([new("Test", root)], cancelled.Token));
        if (OperatingSystem.IsWindows()) return;
        var result = await LocalSkillDiscovery.ScanAsync([new("Test", root)]);
        Assert.Empty(result.Skills); Assert.Single(result.Issues);
    }

    [Fact]
    public async Task Preview_reads_only_a_current_discovered_identity_without_frontmatter_or_writes()
    {
        var root = DirectoryAt("skills");
        var source = await Skill("skills/preview", "---\nname: Preview\ndescription: Metadata\n---\n# 正文\n\n- One\n- Two");
        SkillDiscoveryLocation[] roots = [new("Test", root)];
        var skill = Assert.Single((await LocalSkillDiscovery.ScanAsync(roots)).Skills);
        var preview = await LocalSkillDiscovery.PreviewAsync(roots, skill.Identity);
        Assert.Equal("Preview", preview.Title);
        Assert.StartsWith("# 正文", preview.Markdown);
        Assert.DoesNotContain("description:", preview.Markdown);
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await LocalSkillDiscovery.PreviewAsync(roots, source));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await LocalSkillDiscovery.PreviewAsync(roots, skill.Identity, cancelled.Token));
        File.Delete(Path.Combine(source, "SKILL.md"));
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await LocalSkillDiscovery.PreviewAsync(roots, skill.Identity));
        Assert.Empty(Directory.EnumerateFileSystemEntries(source));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
