using System.Text;
using Longe.LocalStorage;
using Longe.Skill.Library.Local;

namespace Longe.Skill.Library.Tests;

public sealed class LocalSkillLibraryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "longe-library-" + Guid.NewGuid().ToString("N"));
    public LocalSkillLibraryTests() => OwnerOnlyPath.EnsureDirectory(_root);
    private string Folder(string name) { var path = Path.Combine(_root, name); OwnerOnlyPath.EnsureDirectory(path); return path; }
    private SkillManagementIntent Intent(string name = "project-a") => new(SkillManagementChannel.DirectUserCommand, Folder(name));
    private LocalSkillLibrary Library() => new(Folder("library"));
    private async Task<SkillSource> Source(string name = "source", string body = "version one")
    {
        var directory = Folder(name);
        await Write(directory, "SKILL.md", "---\ndescription: stable description\n---\n" + body);
        await Write(directory, "references/example.txt", body);
        return new(SkillSourceKind.Local, directory);
    }
    private static async Task Write(string directory, string path, string text)
    {
        var target = Path.Combine(directory, path);
        OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(target)!);
        await AtomicFile.WriteAsync(target, (stream, token) => stream.WriteAsync(Encoding.UTF8.GetBytes(text), token));
    }

    [Fact]
    public async Task Trusted_system_directory_alias_and_canonical_session_share_one_project_identity()
    {
        if (!OperatingSystem.IsMacOS()) return;
        // 显式使用可信的 /tmp → /private/tmp 系统别名，不依赖 TMPDIR 恰好含有别名。
        var name = "longe-library-project-alias-" + Guid.NewGuid().ToString("N");
        var canonicalProject = Path.Combine("/private/tmp", name);
        OwnerOnlyPath.EnsureDirectory(canonicalProject);
        try
        {
            var project = Path.Combine("/tmp", name);
            await File.WriteAllTextAsync(Path.Combine(project, ".git"), "gitdir: /unused");
            var canonical = Longe.Workspace.WorkspacePaths.CanonicalizeDirectory(project);
            Assert.NotEqual(project, canonical);
            await using var library = Library();
            var imported = await library.ImportAsync(await Source(), "review", 0, new(SkillManagementChannel.DirectUserCommand, project));
            var enabled = await library.EnableAsync(imported.Entries[0].Identity, "review", false, imported.Revision,
                new(SkillManagementChannel.DirectUserCommand, project));
            Assert.Equal(canonical, Assert.Single(enabled.Activations).Project);
            Assert.Equal(canonical, await library.ResolveProjectAsync(project));
            Assert.Equal(canonical, await library.ResolveProjectAsync(canonical));
            var link = Path.Combine(_root, "user-link"); Directory.CreateSymbolicLink(link, project);
            await Assert.ThrowsAsync<LocalPathSecurityException>(async () => await library.ResolveProjectAsync(link));
        }
        finally
        {
            Directory.Delete(canonicalProject, true);
        }
    }

    [Fact]
    public async Task Import_is_complete_idempotent_and_never_enables_globally()
    {
        using var library = Library();
        var source = await Source();
        var imported = await library.ImportAsync(source, "review", 0, Intent());
        var entry = Assert.Single(imported.Entries);
        Assert.Empty(imported.Activations);
        var content = await library.ReadContentAsync(entry.Identity, entry.Current.Digest);
        Assert.Equal("version one", content.ReadText("references/example.txt"));
        var repeated = await library.ImportAsync(source, "review", imported.Revision, Intent());
        Assert.Equal(imported.Revision, repeated.Revision);
        Assert.Single(repeated.Entries);
        using var reopened = Library();
        Assert.Equal(repeated.Revision, (await reopened.ReadAsync()).Revision);
    }

    [Fact]
    public async Task Same_names_from_different_sources_coexist_but_alias_conflicts_are_explicit()
    {
        using var library = Library();
        var first = await library.ImportAsync(await Source("one"), "review", 0, Intent());
        var second = await library.ImportAsync(await Source("two"), "review", first.Revision, Intent());
        Assert.Equal(2, second.Entries.Count);
        Assert.Equal(2, second.Entries.Select(entry => entry.Identity).Distinct().Count());
        var enabled = await library.EnableAsync(first.Entries[0].Identity, "review", false, second.Revision, Intent());
        Assert.Equal(Longe.Workspace.WorkspacePaths.CanonicalizeDirectory(Intent().Cwd), Assert.Single(enabled.Activations).Project);
        var other = second.Entries.Single(entry => entry.Identity != first.Entries[0].Identity);
        await Assert.ThrowsAsync<SkillLibraryConflictException>(async () =>
            await library.EnableAsync(other.Identity, "review", false, enabled.Revision, Intent()));
        Assert.DoesNotContain(enabled.Activations, activation => activation.Project == Intent("project-b").Cwd);
        var user = await library.EnableAsync(other.Identity, "review", true, enabled.Revision, Intent());
        Assert.Contains(user.Activations, activation => activation.Project is null);
    }

    [Fact]
    public async Task Check_does_not_publish_update_requires_preview_and_rollback_keeps_old_resources()
    {
        using var library = Library();
        var source = await Source();
        var imported = await library.ImportAsync(source, "review", 0, Intent());
        var old = imported.Entries[0];
        var enabled = await library.EnableAsync(old.Identity, "review", false, imported.Revision, Intent());
        var original = await library.ReadContentAsync(old.Identity, old.Current.Digest);
        await Write(source.Location, "references/example.txt", "version two");
        var preview = await library.CheckAsync(old.Identity, Intent());
        Assert.NotEqual(preview.CurrentDigest, preview.CandidateDigest);
        Assert.Equal([Longe.Workspace.WorkspacePaths.CanonicalizeDirectory(Intent().Cwd)], preview.AffectedProjects);
        Assert.Equal(old.Current, (await library.ReadAsync()).Entries[0].Current);
        var updated = await library.UpdateAsync(old.Identity, preview.CandidateDigest, enabled.Revision, Intent());
        Assert.Equal("version two", (await library.ReadContentAsync(old.Identity, updated.Entries[0].Current.Digest)).ReadText("references/example.txt"));
        Assert.Equal("version one", original.ReadText("references/example.txt"));
        var rolledBack = await library.RollbackAsync(old.Identity, updated.Revision, Intent());
        Assert.Equal(old.Current.Digest, rolledBack.Entries[0].Current.Digest);
    }

    [Fact]
    public async Task Source_change_after_preview_and_stale_management_revision_both_conflict()
    {
        using var first = Library();
        using var second = Library();
        var source = await Source();
        var imported = await first.ImportAsync(source, "review", 0, Intent());
        var entry = imported.Entries[0];
        var preview = await first.CheckAsync(entry.Identity, Intent());
        await Write(source.Location, "SKILL.md", "changed after preview");
        await Assert.ThrowsAsync<SkillLibraryConflictException>(async () => await first.UpdateAsync(entry.Identity, preview.CandidateDigest, imported.Revision, Intent()));
        await second.EnableAsync(entry.Identity, "review", false, imported.Revision, Intent());
        await Assert.ThrowsAsync<SkillLibraryConflictException>(async () => await first.RemoveAsync(entry.Identity, imported.Revision, Intent()));
        Assert.Single((await first.ReadAsync()).Activations);
    }

    [Fact]
    public async Task Removal_checks_references_and_unrelated_staging_is_never_a_library_entry()
    {
        using var library = Library();
        var imported = await library.ImportAsync(await Source(), "review", 0, Intent());
        var entry = imported.Entries[0];
        var enabled = await library.EnableAsync(entry.Identity, "review", false, imported.Revision, Intent());
        await Assert.ThrowsAsync<SkillLibraryConflictException>(async () => await library.RemoveAsync(entry.Identity, enabled.Revision, Intent()));
        var disabled = await library.DisableAsync("review", false, enabled.Revision, Intent());
        var removed = await library.RemoveAsync(entry.Identity, disabled.Revision, Intent());
        Assert.Empty(removed.Entries);
        OwnerOnlyPath.EnsureDirectory(Path.Combine(Folder("library"), "revisions", "abandoned"));
        using var restarted = Library();
        Assert.Empty((await restarted.ReadAsync()).Entries);
    }

    [Fact]
    public async Task Enable_and_disable_match_alias_using_consistent_path_comparison()
    {
        using var library = Library();
        var source = await Source();
        var imported = await library.ImportAsync(source, "review", 0, Intent());
        var entry = imported.Entries[0];

        var enabled = await library.EnableAsync(entry.Identity, "review", false, imported.Revision, Intent());
        Assert.Single(enabled.Activations);

        if (OperatingSystem.IsWindows())
        {
            await Assert.ThrowsAsync<SkillLibraryConflictException>(async () =>
                await library.EnableAsync(entry.Identity, "REVIEW", false, enabled.Revision, Intent()));

            var disabled = await library.DisableAsync("REVIEW", false, enabled.Revision, Intent());
            Assert.Empty(disabled.Activations);
        }
        else
        {
            var disabledDifferentCase = await library.DisableAsync("REVIEW", false, enabled.Revision, Intent());
            Assert.Single(disabledDifferentCase.Activations);

            var disabledExact = await library.DisableAsync("review", false, disabledDifferentCase.Revision, Intent());
            Assert.Empty(disabledExact.Activations);
        }
    }

    [Fact]
    public async Task Project_resolution_stops_at_git_directory_or_worktree_file()
    {
        using var library = Library();
        var repo = Folder("repo");
        OwnerOnlyPath.EnsureDirectory(Path.Combine(repo, ".git"));
        var child = Path.Combine(repo, "child");
        OwnerOnlyPath.EnsureDirectory(child);
        Assert.Equal(Longe.Workspace.WorkspacePaths.CanonicalizeDirectory(repo), await library.ResolveProjectAsync(child));
        var worktree = Path.Combine(repo, "nested-worktree");
        OwnerOnlyPath.EnsureDirectory(worktree);
        await Write(worktree, ".git", "gitdir: ignored-content");
        var nested = Path.Combine(worktree, "src");
        OwnerOnlyPath.EnsureDirectory(nested);
        Assert.Equal(Longe.Workspace.WorkspacePaths.CanonicalizeDirectory(worktree), await library.ResolveProjectAsync(nested));
    }

    [Fact]
    public async Task Invalid_intent_traversal_corruption_and_cancellation_fail_closed()
    {
        using var library = Library();
        var source = await Source();
        await Assert.ThrowsAsync<ArgumentException>(async () => await library.ImportAsync(source, "../escape", 0, Intent()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await library.ImportAsync(source, "review", 0, Intent() with { Channel = 0 }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await library.ImportAsync(source, "review", 0, Intent(), new CancellationToken(true)));
        await Write(Folder("library"), "registry.json", "broken");
        await Assert.ThrowsAsync<InvalidDataException>(async () => await library.ReadAsync());
    }

    [Fact]
    public async Task Dangling_git_marker_never_enables_into_an_ancestor_project()
    {
        if (OperatingSystem.IsWindows()) return;
        using var library = Library();
        var parent = Folder("parent");
        OwnerOnlyPath.EnsureDirectory(Path.Combine(parent, ".git"));
        var nested = Path.Combine(parent, "worktree");
        OwnerOnlyPath.EnsureDirectory(nested);
        File.CreateSymbolicLink(Path.Combine(nested, ".git"), "missing-target");
        await Assert.ThrowsAsync<LocalPathSecurityException>(async () => await library.ResolveProjectAsync(nested));
    }

    [Fact]
    public async Task Unreadable_project_never_falls_back_to_an_ancestor()
    {
        if (OperatingSystem.IsWindows()) return;
        using var library = Library();
        var parent = Folder("unreadable-parent");
        OwnerOnlyPath.EnsureDirectory(Path.Combine(parent, ".git"));
        var nested = Path.Combine(parent, "worktree");
        OwnerOnlyPath.EnsureDirectory(nested);
        await Write(nested, ".git", "gitdir: ignored");
        File.SetUnixFileMode(nested, UnixFileMode.None);
        try { await Assert.ThrowsAnyAsync<IOException>(async () => await library.ResolveProjectAsync(nested)); }
        finally { File.SetUnixFileMode(nested, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public async Task Windows_source_path_case_does_not_create_a_second_identity()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var library = Library();
        var source = await Source();
        var imported = await library.ImportAsync(source, "review", 0, Intent());
        var repeated = await library.ImportAsync(source with { Location = source.Location.ToUpperInvariant() }, "review", imported.Revision, Intent());
        Assert.Single(repeated.Entries);
        Assert.Equal(imported.Revision, repeated.Revision);
    }

    [Fact]
    public async Task Content_subdirectories_are_durable_before_registry_and_failed_sync_does_not_publish()
    {
        var source = await Source();
        await Write(source.Location, "references/nested/file.txt", "nested");
        var root = Folder("library");
        var synced = new List<(string Path, bool Published)>();
        using (var failing = new LocalSkillLibrary(root, path =>
        {
            if (path.EndsWith("nested", StringComparison.Ordinal)) throw new IOException("sync failed");
        }))
        {
            await Assert.ThrowsAsync<IOException>(async () => await failing.ImportAsync(source, "review", 0, Intent()));
            Assert.Empty((await failing.ReadAsync()).Entries);
        }
        using var library = new LocalSkillLibrary(root, path => synced.Add((path, File.Exists(Path.Combine(root, "registry.json")))));
        await library.ImportAsync(source, "review", 0, Intent());
        var nestedIndex = synced.FindIndex(item => item.Path.EndsWith("nested", StringComparison.Ordinal));
        var referencesIndex = synced.FindIndex(item => item.Path.EndsWith("references", StringComparison.Ordinal));
        Assert.True(nestedIndex >= 0 && referencesIndex > nestedIndex);
        Assert.False(synced[nestedIndex].Published);
        Assert.Equal((root, true), synced[^1]);
    }

    [Fact]
    public async Task Published_revision_survives_post_publication_sync_failure()
    {
        var source = await Source();
        var root = Folder("published-sync-failure");
        var rootSyncs = 0;
        var canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        using (var failing = new LocalSkillLibrary(root, path =>
        {
            var canonicalPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (string.Equals(canonicalPath, canonicalRoot,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                && ++rootSyncs == 2)
            {
                throw new IOException("post-publication sync failed");
            }
        }))
        {
            await Assert.ThrowsAsync<IOException>(async () => await failing.ImportAsync(source, "review", 0, Intent()));
        }

        using var reopened = new LocalSkillLibrary(root);
        var snapshot = await reopened.ReadAsync();
        var entry = Assert.Single(snapshot.Entries);
        var content = await reopened.ReadContentAsync(entry.Identity, entry.Current.Digest);
        Assert.Equal("version one", content.ReadText("references/example.txt"));
        Assert.True(Directory.Exists(Path.Combine(root, "revisions", entry.Current.StorageId)));
    }

    [Fact]
    public async Task Two_writers_with_one_expected_revision_cannot_lose_an_update()
    {
        using var first = Library();
        using var second = Library();
        var one = await Source("concurrent-one");
        var two = await Source("concurrent-two");
        async Task<bool> Import(LocalSkillLibrary library, SkillSource source)
        {
            try { await library.ImportAsync(source, "review", 0, Intent()); return true; }
            catch (SkillLibraryConflictException) { return false; }
        }
        var outcomes = await Task.WhenAll(Import(first, one), Import(second, two));
        Assert.Single(outcomes, success => success);
        var stored = await first.ReadAsync();
        Assert.Equal(1, stored.Revision);
        Assert.Single(stored.Entries);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
