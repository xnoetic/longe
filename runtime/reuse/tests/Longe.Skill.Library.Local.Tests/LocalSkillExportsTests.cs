using Longe.LocalStorage;

namespace Longe.Skill.Library.Local.Tests;

public sealed class LocalSkillExportsTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "longe-exports-" + Guid.NewGuid().ToString("N"));
    private LocalSkillLibrary _library = null!;
    private LocalSkillExports _exports = null!;
    private string _identity = "";
    private SkillManagementIntent Intent => new(SkillManagementChannel.DirectUserCommand, Path.Combine(_root, "project"));
    public async Task InitializeAsync()
    {
        OwnerOnlyPath.EnsureDirectory(Path.Combine(_root, "source")); OwnerOnlyPath.EnsureDirectory(Intent.Cwd);
        await File.WriteAllTextAsync(Path.Combine(_root, "source", "SKILL.md"), "first body");
        _library = new LocalSkillLibrary(Path.Combine(_root, "library"));
        _exports = new LocalSkillExports(Path.Combine(_root, "exports"), _library);
        _identity = (await _library.ImportAsync(new(SkillSourceKind.Local, Path.Combine(_root, "source")), "review", 0, Intent)).Entries[0].Identity;
    }
    [Theory]
    [InlineData(".claude", false)]
    [InlineData(".claude", true)]
    [InlineData(".claude/skills", false)]
    [InlineData(".claude/skills", true)]
    [InlineData(".agents", false)]
    [InlineData(".agents", true)]
    [InlineData(".agents/skills", false)]
    [InlineData(".agents/skills", true)]
    public async Task Invalid_external_root_is_reported_without_hiding_the_other_target(string relative, bool link)
    {
        if (link && OperatingSystem.IsWindows()) return; // Windows 链接权限不作本机测试前提。
        var invalidTarget = relative.StartsWith(".claude", StringComparison.Ordinal) ? SkillExportTarget.Claude : SkillExportTarget.Universal;
        var validTarget = invalidTarget == SkillExportTarget.Claude ? SkillExportTarget.Universal : SkillExportTarget.Claude;
        var state = await _exports.ExportAsync(_identity, "review", validTarget, 1, 0, Intent);
        var obstacle = Path.Combine(Intent.Cwd, relative);
        OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(obstacle)!);
        if (link) Directory.CreateSymbolicLink(obstacle, Path.Combine(_root, "source"));
        else await File.WriteAllTextAsync(obstacle, "external file");
        var observations = await _exports.ObserveAsync(Intent);
        Assert.Contains(observations, item => item.Target == invalidTarget && item.Status == "invalid" && item.Installation is null);
        Assert.Contains(observations, item => item.Target == validTarget && item.Status == "current");
        Assert.Equal(state.Revision, (await _exports.ReadAsync()).Revision);
        Assert.Equal(1, (await _library.ReadAsync()).Revision);
        if (link) Assert.NotNull(new DirectoryInfo(obstacle).LinkTarget);
        else Assert.Equal("external file", await File.ReadAllTextAsync(obstacle));
    }

    [Theory]
    [InlineData(SkillExportTarget.Universal, ".agents")]
    [InlineData(SkillExportTarget.Claude, ".claude")]
    public async Task Export_is_explicit_idempotent_and_syncs_only_on_request(SkillExportTarget target, string folder)
    {
        var state = await _exports.ExportAsync(_identity, "review", target, 1, 0, Intent);
        var path = Path.Combine(Intent.Cwd, folder, "skills", "review", "SKILL.md");
        Assert.Equal("first body", await File.ReadAllTextAsync(path));
        Assert.Empty((await _library.ReadAsync()).Activations);
        var repeated = await _exports.ExportAsync(_identity, "review", target, 1, state.Revision, Intent);
        Assert.Equal(state.Revision, repeated.Revision);
        await File.WriteAllTextAsync(Path.Combine(_root, "source", "SKILL.md"), "second body");
        var preview = await _library.CheckAsync(_identity, Intent);
        await _library.UpdateAsync(_identity, preview.CandidateDigest, 1, Intent);
        Assert.Equal("behind", Assert.Single(await _exports.ObserveAsync(Intent)).Status);
        Assert.Equal("first body", await File.ReadAllTextAsync(path));
        var synced = await _exports.ExportAsync(_identity, "review", target, 2, state.Revision, Intent);
        Assert.Equal("second body", await File.ReadAllTextAsync(path));
        await _exports.RemoveAsync(synced.Installations[0].Id, synced.Revision, Intent);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }
    [Fact]
    public async Task External_edits_and_unmanaged_targets_are_never_overwritten_or_removed()
    {
        var state = await _exports.ExportAsync(_identity, "review", SkillExportTarget.Universal, 1, 0, Intent);
        var path = Path.Combine(Intent.Cwd, ".agents", "skills", "review");
        await File.WriteAllTextAsync(Path.Combine(path, "SKILL.md"), "user edit");
        Assert.Equal("modified", Assert.Single(await _exports.ObserveAsync(Intent)).Status);
        await Assert.ThrowsAsync<SkillLibraryConflictException>(async () => await _exports.RemoveAsync(state.Installations[0].Id, state.Revision, Intent));
        await Assert.ThrowsAsync<SkillLibraryConflictException>(async () => await _exports.ExportAsync(_identity, "review", SkillExportTarget.Universal, 1, state.Revision, Intent));
        var unmanaged = Path.Combine(Intent.Cwd, ".agents", "skills", "manual"); OwnerOnlyPath.EnsureDirectory(unmanaged);
        await File.WriteAllTextAsync(Path.Combine(unmanaged, "SKILL.md"), "manual body");
        await Assert.ThrowsAsync<SkillLibraryConflictException>(async () => await _exports.ExportAsync(_identity, "manual", SkillExportTarget.Universal, 1, state.Revision, Intent));
        Assert.Equal("user edit", await File.ReadAllTextAsync(Path.Combine(path, "SKILL.md")));
        Assert.Contains(await _exports.ObserveAsync(Intent), item => item.Status == "unmanaged" && item.Alias == "manual");
    }
    [Theory]
    [InlineData("prepared")]
    [InlineData("retired")]
    [InlineData("published")]
    public async Task Interrupted_sync_recovers_from_its_exact_prepared_revision(string step)
    {
        var first = await _exports.ExportAsync(_identity, "review", SkillExportTarget.Universal, 1, 0, Intent);
        await File.WriteAllTextAsync(Path.Combine(_root, "source", "SKILL.md"), "second body");
        var preview = await _library.CheckAsync(_identity, Intent); await _library.UpdateAsync(_identity, preview.CandidateDigest, 1, Intent);
        await using (var broken = new LocalSkillExports(Path.Combine(_root, "exports"), _library, point => { if (point == step) throw new IOException("simulated process interruption"); }))
            await Assert.ThrowsAsync<IOException>(async () => await broken.ExportAsync(_identity, "review", SkillExportTarget.Universal, 2, first.Revision, Intent));
        var pending = await _exports.ReadAsync(); Assert.NotNull(pending.Pending);
        await File.WriteAllTextAsync(Path.Combine(_root, "source", "SKILL.md"), "unpreviewed third body");
        var recovered = await _exports.RecoverAsync(pending.Revision, Intent);
        Assert.Null(recovered.Pending);
        Assert.Equal("second body", await File.ReadAllTextAsync(Path.Combine(Intent.Cwd, ".agents", "skills", "review", "SKILL.md")));
        Assert.Single(Directory.EnumerateFileSystemEntries(Path.Combine(Intent.Cwd, ".agents", "skills")));
    }

    [Theory]
    [InlineData(".git")]
    [InlineData("user-empty-folder")]
    public async Task Added_empty_directories_are_external_changes_that_block_removal(string name)
    {
        var state = await _exports.ExportAsync(_identity, "review", SkillExportTarget.Universal, 1, 0, Intent);
        var path = Path.Combine(Intent.Cwd, ".agents", "skills", "review", name); OwnerOnlyPath.EnsureDirectory(path);
        await Assert.ThrowsAsync<SkillLibraryConflictException>(async () => await _exports.RemoveAsync(state.Installations[0].Id, state.Revision, Intent));
        Assert.True(Directory.Exists(path)); Assert.Null((await _exports.ReadAsync()).Pending);
    }

    [Fact]
    public async Task Recovery_preserves_an_external_winner_after_old_export_was_retired()
    {
        var first = await _exports.ExportAsync(_identity, "review", SkillExportTarget.Universal, 1, 0, Intent);
        await using (var broken = new LocalSkillExports(Path.Combine(_root, "exports"), _library, point => { if (point == "retired") throw new IOException("interrupted"); }))
            await Assert.ThrowsAsync<IOException>(async () => await broken.RemoveAsync(first.Installations[0].Id, first.Revision, Intent));
        var path = Path.Combine(Intent.Cwd, ".agents", "skills", "review"); OwnerOnlyPath.EnsureDirectory(path);
        await File.WriteAllTextAsync(Path.Combine(path, "SKILL.md"), "user winner");
        var pending = await _exports.ReadAsync();
        await Assert.ThrowsAsync<SkillLibraryConflictException>(async () => await _exports.RecoverAsync(pending.Revision, Intent));
        Assert.Equal("user winner", await File.ReadAllTextAsync(Path.Combine(path, "SKILL.md")));
        Assert.NotNull((await _exports.ReadAsync()).Pending);
    }
    public async Task DisposeAsync() { await _exports.DisposeAsync(); await _library.DisposeAsync(); Directory.Delete(_root, true); }

    [Fact]
    public async Task Authority_target_and_retirement_ancestors_are_durable_before_mutation()
    {
        var synced = new List<string>(); string? failAt = null;
        await using var exports = new LocalSkillExports(Path.Combine(_root, "exports"), _library, null, path =>
        { synced.Add(path); if (path == failAt) throw new IOException("sync failed"); });
        Assert.Contains(_root, synced);
        failAt = Path.Combine(Longe.Workspace.WorkspacePaths.CanonicalizeDirectory(Intent.Cwd), ".agents");
        await Assert.ThrowsAsync<IOException>(async () => await exports.ExportAsync(_identity, "review", SkillExportTarget.Universal, 1, 0, Intent));
        Assert.Null((await exports.ReadAsync()).Pending);
        Assert.False(Directory.Exists(Path.Combine(failAt, "skills", "review")));
        failAt = null;
        var first = await exports.ExportAsync(_identity, "review", SkillExportTarget.Universal, 1, 0, Intent);
        failAt = Path.Combine(Longe.Workspace.WorkspacePaths.CanonicalizeDirectory(Intent.Cwd), ".longe", "skill-exports", "history");
        await Assert.ThrowsAsync<IOException>(async () => await exports.RemoveAsync(first.Installations[0].Id, first.Revision, Intent));
        Assert.Null((await exports.ReadAsync()).Pending);
        Assert.True(File.Exists(Path.Combine(Intent.Cwd, ".agents", "skills", "review", "SKILL.md")));
    }

    [Fact]
    public async Task Case_differing_on_disk_alias_matches_managed_installation_on_case_insensitive_filesystems()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows()) return;
        await _exports.ExportAsync(_identity, "review", SkillExportTarget.Universal, 1, 0, Intent);
        var skillsRoot = Path.Combine(Intent.Cwd, ".agents", "skills");
        var lowerPath = Path.Combine(skillsRoot, "review");
        var tempPath = Path.Combine(skillsRoot, "review-tmp-rename");
        var upperPath = Path.Combine(skillsRoot, "Review");
        Directory.Move(lowerPath, tempPath);
        Directory.Move(tempPath, upperPath);

        var observations = await _exports.ObserveAsync(Intent);
        var universal = Assert.Single(observations, item => item.Target == SkillExportTarget.Universal);
        Assert.Equal("current", universal.Status);
        Assert.NotNull(universal.Installation);
    }
}
