using System.Text;
using Longe.LocalStorage;
using Longe.Skill.Library.Local;

namespace Longe.Skill.Library.Tests;

/// <summary>
/// What the skill library application (semantics/skills, D-100) added to the moved engine: taking in exactly what the
/// user looked at, setting a skill aside and back, taking a damaged one again, and keeping two versions and no more.
/// </summary>
public sealed class LibraryApplicationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "longe-library-" + Guid.NewGuid().ToString("N"));
    private SkillManagementIntent Intent => new(SkillManagementChannel.AuthenticatedWeb, _root);
    private string Home => Path.Combine(_root, "library");
    private string[] Kept => Directory.GetDirectories(Path.Combine(Home, "revisions")).Select(path => Path.GetFileName(path)!).ToArray();

    public LibraryApplicationTests() => OwnerOnlyPath.EnsureDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task<(SkillSource Source, string Digest)> Write(string text, string folder = "weekly-report")
    {
        var directory = Path.Combine(_root, folder);
        Directory.CreateDirectory(Path.Combine(directory, "scripts"));
        await File.WriteAllTextAsync(Path.Combine(directory, "SKILL.md"), $"---\nname: 写周报\ndescription: 整理一周\n---\n{text}\n");
        await File.WriteAllTextAsync(Path.Combine(directory, "scripts", "collect.sh"), "echo " + text);
        return (new(SkillSourceKind.Local, directory), (await LocalContentSnapshot.CaptureDirectoryAsync(directory)).Digest);
    }

    [Fact]
    public async Task A1_A15_Only_what_was_looked_at_is_taken_in_and_enabling_it_is_the_same_step()
    {
        await using var library = new LocalSkillLibrary(Home);
        var (source, seen) = await Write("一");
        var (_, later) = await Write("二");
        await Assert.ThrowsAsync<SkillLibraryConflictException>(async () => await library.AddAsync(source, "s1", seen, enable: true, 0, Intent));
        Assert.Equal(0, (await library.ReadAsync()).Revision);
        Assert.False(Directory.Exists(Path.Combine(Home, "revisions")) && Kept.Length > 0);

        var added = await library.AddAsync(source, "s1", later, enable: true, 0, Intent);
        var entry = Assert.Single(added.Entries);
        Assert.Equal((1L, later, false), (added.Revision, entry.Current.Digest, entry.Removed));
        Assert.Equal(new ProjectActivation(null, "s1", entry.Identity), Assert.Single(added.Activations));
        // The same folder again is not another skill, whatever it holds by now.
        await Assert.ThrowsAsync<SkillLibraryConflictException>(async () => await library.AddAsync(source, "s2", later, enable: false, 1, Intent));

        var (other, digest) = await Write("三", "other");
        Assert.Single((await library.AddAsync(other, "s2", digest, enable: false, 1, Intent)).Activations);
    }

    [Fact]
    public async Task A11_Set_aside_and_back_changes_nothing_else()
    {
        SkillLibrarySnapshot before;
        await using (var library = new LocalSkillLibrary(Home))
        {
            var (source, first) = await Write("一");
            var added = await library.AddAsync(source, "s1", first, enable: true, 0, Intent);
            var (_, second) = await Write("二");
            before = await library.UpdateAsync(added.Entries[0].Identity, second, added.Revision, Intent);
            var aside = await library.SetRemovedAsync(before.Entries[0].Identity, removed: true, before.Revision, Intent);
            Assert.Equal(before.Entries[0] with { Removed = true }, Assert.Single(aside.Entries));
            Assert.Equal(before.Activations, aside.Activations);
            Assert.Equal(aside.Revision, (await library.SetRemovedAsync(before.Entries[0].Identity, removed: true, aside.Revision, Intent)).Revision);
        }
        await using (var library = new LocalSkillLibrary(Home))
        {
            var entry = Assert.Single((await library.ReadAsync()).Entries);
            Assert.True(entry.Removed);
            foreach (var kept in new[] { entry.Current, entry.Previous! })
                Assert.Equal(kept.Digest, (await library.ReadContentAsync(entry.Identity, kept.Digest)).Digest);
            var back = await library.SetRemovedAsync(entry.Identity, removed: false, before.Revision + 1, Intent);
            Assert.Equal(before.Entries, back.Entries);
            Assert.Equal(before.Activations, back.Activations);
            Assert.Equal(before.Revision + 2, back.Revision);
        }
    }

    [Fact]
    public async Task A17_A_damaged_version_is_taken_again_even_though_its_folder_did_not_change()
    {
        await using var library = new LocalSkillLibrary(Home);
        var (source, first) = await Write("一");
        var added = await library.AddAsync(source, "s1", first, enable: true, 0, Intent);
        var (_, second) = await Write("二");
        var updated = await library.UpdateAsync(added.Entries[0].Identity, second, 1, Intent);
        var identity = updated.Entries[0].Identity;
        Assert.Equal(updated.Revision, (await library.UpdateAsync(identity, second, updated.Revision, Intent)).Revision);

        await File.AppendAllTextAsync(Path.Combine(Home, "revisions", updated.Entries[0].Current.StorageId, "SKILL.md"), "改过");
        await Assert.ThrowsAsync<InvalidDataException>(async () => await library.ReadContentAsync(identity, second));
        var again = Assert.Single((await library.UpdateAsync(identity, second, updated.Revision, Intent)).Entries);
        Assert.NotEqual(updated.Entries[0].Current.StorageId, again.Current.StorageId);
        Assert.Equal(updated.Entries[0].Previous, again.Previous);
        Assert.Equal(second, (await library.ReadContentAsync(identity, second)).Digest);
        Assert.Equal(first, (await library.ReadContentAsync(identity, first)).Digest);

        // Gone altogether is damaged too.
        Directory.Delete(Path.Combine(Home, "revisions", again.Current.StorageId), recursive: true);
        await library.UpdateAsync(identity, second, updated.Revision + 1, Intent);
        Assert.Equal(second, (await library.ReadContentAsync(identity, second)).Digest);
    }

    [Fact]
    public async Task A16_Versions_nobody_can_go_back_to_leave_the_disk()
    {
        await using var library = new LocalSkillLibrary(Home);
        await library.PruneAsync();
        var (source, digest) = await Write("一");
        var state = await library.AddAsync(source, "s1", digest, enable: true, 0, Intent);
        foreach (var text in new[] { "二", "三" })
            state = await library.UpdateAsync(state.Entries[0].Identity, (await Write(text)).Digest, state.Revision, Intent);
        state = await library.SetRemovedAsync(state.Entries[0].Identity, removed: true, state.Revision, Intent);
        Assert.Equal(3, Kept.Length);
        await library.PruneAsync();
        var entry = Assert.Single((await library.ReadAsync()).Entries);
        Assert.Equal(new[] { entry.Current.StorageId, entry.Previous!.StorageId }.Order(), Kept.Order());
        Assert.Equal(state.Revision, (await library.ReadAsync()).Revision);
        foreach (var kept in new[] { entry.Current, entry.Previous })
            Assert.Equal(kept.Digest, (await library.ReadContentAsync(entry.Identity, kept.Digest)).Digest);

        // Without the list, or with one that cannot be read, there is no telling what is still wanted.
        var registry = Path.Combine(Home, "registry.json");
        var text2 = await File.ReadAllBytesAsync(registry);
        await File.WriteAllTextAsync(registry, "{");
        await Assert.ThrowsAsync<InvalidDataException>(async () => await library.PruneAsync());
        File.Delete(registry);
        await library.PruneAsync();
        Assert.Equal(2, Kept.Length);
        await File.WriteAllBytesAsync(registry, text2);
    }

    [Theory]
    [InlineData("name: 写周报\ndescription: 整理一周\nversion: 1.0", "写周报", "整理一周", "1.0")]
    [InlineData("name: weekly-report\ndescription: d\nmetadata:\n  author: x\n  version: \"0.2.0\"", "weekly-report", "d", "0.2.0")]
    [InlineData("name: ' 写周报 '\ndescription: |\n  第一行\n  第二行\nmetadata:\n  - version", "写周报", "第一行\n第二行", null)]
    [InlineData("name: ''\ntitle: 别的", null, null, null)]
    public void What_a_document_says_about_itself(string declared, string? name, string? description, string? version)
    {
        var document = SkillDocument.Parse("---\n" + declared + "\n---\n# 标题\n");
        Assert.Equal((name, description, version), (document.Name, document.Description, document.Version));
    }

    [Fact]
    public async Task S1_Discovery_says_the_name_the_document_declares()
    {
        var (source, _) = await Write("一");
        await File.WriteAllTextAsync(Path.Combine(source.Location, "SKILL.md"), "---\nname: 写周报\ntitle: 周报大师\ndescription: 整理一周\n---\n", Encoding.UTF8);
        var found = Assert.Single((await LocalSkillDiscovery.ScanAsync([new("Claude", _root)])).Skills);
        Assert.Equal(("weekly-report", "周报大师", "写周报"), (found.Name, found.Title, found.Declared));
    }
}
