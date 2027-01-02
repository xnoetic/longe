using System.Text.Json;
using Longe.Core;

namespace Longe.Skill.Worker.Tests;

/// <summary>Skills R-9, S-7. All agent locations live in the worker's isolated HOME.</summary>
public sealed partial class SkillLibraryTests
{
    private async Task<JsonElement> Locations() => await Own("locations",new { from=0 });

    private async Task<JsonElement> InstallAt(JsonElement item, string provider, string alias)
    {
        var target = Assert.Single((await Locations()).GetProperty("targets").EnumerateArray(),row => Said(row,"provider") == provider);
        return await Own("install",new { id=Said(item,"id"),digest=Said(item,"digest"),revision=(await Kept()).Revision,
            target=Said(target,"id"),alias });
    }

    private async Task<(string id,string digest)> Inspect(string path)
    {
        var installations = (await Own("scan",new { from=0 })).GetProperty("skills").EnumerateArray()
            .SelectMany(row => row.GetProperty("installations").EnumerateArray());
        var location = Assert.Single(installations,row => Said(row,"place") == "~/" + Path.GetRelativePath(User,path));
        Assert.True(location.GetProperty("removable").GetBoolean());
        return (Said(location,"id")!,Said(await Own("look",new { path }),"digest")!);
    }

    private async Task<(string id,string digest)> DeleteAt(string path)
    {
        var (id,digest) = await Inspect(path);
        var reply = await Own("uninstall",new { id,digest });
        Assert.Null(Said(reply,"refused"));
        Assert.False(Directory.Exists(path));
        return (Said(reply,"id")!,digest);
    }

    [Fact]
    public async Task A25_Install_copies_the_kept_version_including_supporting_files_and_preserves_existing_locations()
    {
        var original = Put("source");
        Assert.Null(await Import(original));
        var kept = await Kept("写周报");
        var expected = File.ReadAllText(Path.Combine(original,"scripts/collect.sh"));
        File.WriteAllText(Path.Combine(original,"scripts/collect.sh"),"newer external script");
        var first = Path.Combine(User,".claude/skills/weekly");
        var second = Path.Combine(User,".codex/skills/写周报");
        Assert.Equal("~/.claude/skills/weekly",Said(await InstallAt(kept,"Claude","weekly"),"place"));
        Assert.Equal("~/.codex/skills/写周报",Said(await InstallAt(kept,"Codex","写周报"),"place"));
        foreach (var path in new[] { first,second })
        {
            Assert.Equal(expected,File.ReadAllText(Path.Combine(path,"scripts/collect.sh")));
            Assert.Equal(Said(kept,"digest"),Said(await Own("look",new { path }),"digest"));
        }
        var before = Everything(second);
        File.WriteAllText(Path.Combine(first,"scripts/collect.sh"),"my edit");
        Assert.Equal("occupied",Said(await InstallAt(kept,"Claude","weekly"),"refused"));
        Assert.Equal("my edit",File.ReadAllText(Path.Combine(first,"scripts/collect.sh")));
        await DeleteAt(first);
        Assert.Equal(before,Everything(second));
        Assert.Equal(Said(kept,"digest"),Said(await Kept("写周报"),"digest"));
    }

    [Fact]
    public async Task A25_A_bundled_skill_installs_without_modifying_an_existing_agent_directories_permissions()
    {
        var root = Path.Combine(User,OperatingSystem.IsMacOS() ? "Library/Application Support" : ".config","CindyGlobal/codex-home/skills");
        Directory.CreateDirectory(root);
        var mode = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(root);
        var state = await Own("state",new { from=0 });
        var item = Assert.Single(state.GetProperty("bundled").EnumerateArray(),row => Said(row,"name") == "灯下排版");
        var reply = await InstallAt(item,"CindyGlobal","dengxia-typeset");
        Assert.Null(Said(reply,"refused"));
        var path = Path.Combine(root,"dengxia-typeset");
        Assert.Equal(await Read("text",from => new { digest=Said(item,"digest"),from },Own),
            File.ReadAllText(Path.Combine(path,"SKILL.md")));
        if (!OperatingSystem.IsWindows()) Assert.Equal(mode,File.GetUnixFileMode(root));
        await Inspect(path);
        Assert.Empty((await Kept()).Skills);
    }

    [Fact]
    public async Task A25_User_installed_skill_is_recoverable_at_the_original_path_after_restart_without_overwriting_a_winner()
    {
        var path = Put(".gemini/skills/team/weekly");
        var before = Everything(path);
        var (id,digest) = await DeleteAt(path);
        Assert.Empty((await Kept()).Skills);
        await Do(library,"disable");
        await Do(library,"enable");
        own = await Visit(library);
        var item = Assert.Single((await Locations()).GetProperty("deleted").EnumerateArray());
        Assert.Equal((id,digest,"Gemini","~/.gemini/skills/team/weekly"),
            (Said(item,"id"),Said(item,"digest"),Said(item,"provider"),Said(item,"place")));
        File.WriteAllText(path,"another winner");
        Assert.Equal("occupied",Said(await Own("reinstall",new { id,digest }),"refused"));
        Assert.Equal("another winner",File.ReadAllText(path));
        File.Delete(path);
        Assert.Equal(Said(item,"place"),Said(await Own("reinstall",new { id,digest }),"place"));
        Assert.Equal(before,Everything(path));
        Assert.Empty((await Locations()).GetProperty("deleted").EnumerateArray());
        Assert.NotNull(Said(await Own("reinstall",new { id,digest }),"refused"));
        Assert.Equal(before,Everything(path));
    }

    [Fact]
    public async Task A26_Only_current_library_entries_and_one_directory_name_can_be_installed()
    {
        var file = Put("source");
        Assert.Null(await Import(file));
        var item = await Kept("写周报");
        foreach (var alias in new[] { "..","../other",".system","a/b","a\\b","/tmp/other","hidden\n","name\u200b",new string('x',65) })
            Assert.Equal("alias",Said(await InstallAt(item,"Cursor",alias),"refused"));
        var id = Said(item,"id");
        var digest = Said(item,"digest");
        var revision = (await Kept()).Revision;
        Assert.Equal("location",Said(await Own("install",new { id,digest,revision,target=file,alias="review" }),"refused"));
        Assert.Null(await Change("remove",id!));
        Assert.Equal("changed",Said(await InstallAt(item,"Cursor","review"),"refused"));
        Assert.False(Directory.Exists(Path.Combine(User,".cursor")));
        foreach (var operation in new[] { "locations","install","uninstall","reinstall" })
            Assert.Equal("INTERFACE_NOT_DECLARED",(await Assert.ThrowsAsync<HostError>(() => Wired(operation,new { }))).Code);
    }

    [Fact]
    public async Task A26_Changed_folder_and_arbitrary_paths_cannot_be_removed()
    {
        var path = Put(".copilot/skills/review");
        var (id,digest) = await Inspect(path);
        File.WriteAllText(Path.Combine(path,"scripts/collect.sh"),"changed since the preview");
        var before = Everything(path);
        Assert.Equal("changed",Said(await Own("uninstall",new { id,digest }),"refused"));
        Assert.Equal("location",Said(await Own("uninstall",new { id=path,digest }),"refused"));
        Assert.Equal("archive",Said(await Own("reinstall",new { id="../review",digest }),"refused"));
        Assert.Equal(before,Everything(path));
        Assert.Empty((await Locations()).GetProperty("deleted").EnumerateArray());
    }

    [Fact]
    public async Task A26_A_replacement_directory_with_the_same_files_does_not_inherit_the_old_confirmation()
    {
        var path = Put(".claude/skills/weekly");
        var (id,digest) = await Inspect(path);
        Directory.Move(path,Path.Combine(User,"old-weekly"));
        Put(".claude/skills/weekly");
        var replacement = await Inspect(path);
        Assert.Equal(digest,replacement.digest);
        Assert.NotEqual(id,replacement.id);
        Assert.Equal("location",Said(await Own("uninstall",new { id,digest }),"refused"));
        Assert.True(File.Exists(Path.Combine(path,"SKILL.md")));
    }

    [Fact]
    public async Task A26_Symlinks_and_shared_sources_cannot_be_written_through_or_removed()
    {
        var source = Put(".agents/skills/example");
        var (id,digest) = await Inspect(source);
        Assert.Null(await Import(source));
        var before = Everything(source);
        Directory.CreateSymbolicLink(Path.Combine(User,".cursor"),Path.Combine(User,".agents"));
        var row = Assert.Single((await Own("scan",new { from=0 })).GetProperty("skills").EnumerateArray());
        var entries = row.GetProperty("installations").EnumerateArray().ToArray();
        Assert.Equal(2,entries.Length);
        Assert.All(entries,entry => Assert.False(entry.GetProperty("removable").GetBoolean()));
        Assert.Equal("link",Said(await Own("uninstall",new { id,digest }),"refused"));
        var kept = await Kept("写周报");
        Assert.Equal("link",Said(await InstallAt(kept,"Cursor","other"),"refused"));
        Directory.CreateSymbolicLink(Path.Combine(User,".agents/skills/alias"),source);
        Assert.Equal("link",Said(await InstallAt(kept,"Universal","alias"),"refused"));
        Assert.False(Directory.Exists(Path.Combine(User,".agents/skills/other")));
        Assert.Equal(before,Everything(source));
    }

    [Fact]
    public async Task A26_Deleting_a_source_requires_an_exhaustive_scan_of_other_installations()
    {
        var source = Put(".agents/skills/weekly");
        var (id,digest) = await Inspect(source);
        // A new alias appears later than a root at which the discovery budget runs out.
        var crowded = Directory.CreateDirectory(Path.Combine(User,".claude/skills"));
        for (var index = 0; index < 4096; index++) File.WriteAllText(Path.Combine(crowded.FullName,index + ".txt"),"");
        var alias = Path.Combine(User,".cursor");
        Directory.CreateSymbolicLink(alias,Path.Combine(User,".agents"));
        var page = await Own("scan",new { from=0 });
        Assert.Contains(page.GetProperty("issues").EnumerateArray(),issue => Said(issue,"kind") == "limit");
        var item = Assert.Single(page.GetProperty("skills").EnumerateArray());
        var location = Assert.Single(item.GetProperty("installations").EnumerateArray());
        Assert.False(location.GetProperty("removable").GetBoolean());
        Assert.NotNull(Said(await Own("uninstall",new { id,digest }),"refused"));
        Assert.True(File.Exists(Path.Combine(alias,"skills/weekly/SKILL.md")));
        Assert.Empty((await Locations()).GetProperty("deleted").EnumerateArray());
    }

    [Fact]
    public async Task A26_All_aliases_in_one_root_remain_visible_and_read_only_across_pages()
    {
        var source = Put(".claude/skills/weekly");
        var (id,digest) = await Inspect(source);
        var root = Path.GetDirectoryName(source)!;
        var names = new HashSet<string> { "~/.claude/skills/weekly" };
        for (var index = 0; index < 240; index++)
        {
            var name = "copy-" + new string('x',90) + index;
            Directory.CreateSymbolicLink(Path.Combine(root,name),source);
            names.Add("~/.claude/skills/" + name);
        }
        Put(".claude/skills/zzz","另一份");
        var other = 0;
        for (int? from = 0; from != null;)
        {
            var page = await Own("scan",new { from });
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(page.GetRawText()) <= 64 * 1024);
            foreach (var row in page.GetProperty("skills").EnumerateArray())
            {
                if (Said(row,"name") == "另一份") { other++; continue; }
                foreach (var item in row.GetProperty("installations").EnumerateArray())
                {
                    Assert.True(names.Remove(Said(item,"place")!));
                    Assert.False(item.GetProperty("removable").GetBoolean());
                }
            }
            from = page.TryGetProperty("next",out var next) ? next.GetInt32() : null;
        }
        Assert.Empty(names);
        Assert.Equal(1,other);
        Assert.Equal("link",Said(await Own("uninstall",new { id,digest }),"refused"));
        Assert.True(Directory.Exists(source));
    }

    [Theory]
    [InlineData(".gemini/skills")]
    [InlineData(".gemini/skills/team")]
    public async Task A26_Restoring_into_a_new_ancestor_skill_preserves_both_skills(string ancestor)
    {
        var path = Put(".gemini/skills/team/weekly");
        var (id,digest) = await DeleteAt(path);
        var document = Path.Combine(User,ancestor,"SKILL.md");
        File.WriteAllText(document,"A new skill");
        Assert.Equal("occupied",Said(await Own("reinstall",new { id,digest }),"refused"));
        Assert.False(Directory.Exists(path));
        Assert.Equal("A new skill",File.ReadAllText(document));
        Assert.Equal(id,Said(Assert.Single((await Locations()).GetProperty("deleted").EnumerateArray()),"id"));
        File.Delete(document);
        Assert.Null(Said(await Own("reinstall",new { id,digest }),"refused"));
        Assert.Equal(digest,(await Inspect(path)).digest);
    }

    [Theory]
    [InlineData("receipt")]
    [InlineData("content")]
    [InlineData("mode")]
    [InlineData("parent")]
    public async Task A26_Restore_checks_the_receipt_archived_bytes_and_original_parent(string changed)
    {
        if (OperatingSystem.IsWindows() && changed == "mode") return;
        var path = Put(".config/opencode/skills/review");
        var (id,digest) = await DeleteAt(path);
        var bin = Path.Combine(Path.GetDirectoryName(Private)!,"deleted-skills");
        switch (changed)
        {
            case "receipt": File.AppendAllText(Path.Combine(bin,id + ".json")," "); break;
            case "content": File.AppendAllText(Path.Combine(bin,id,"scripts/render.py"),"another version"); break;
            case "mode" when !OperatingSystem.IsWindows():
                var script = Path.Combine(bin,id,"scripts/collect.sh");
                File.SetUnixFileMode(script,File.GetUnixFileMode(script) | UnixFileMode.UserExecute);
                break;
            case "parent":
                var parent = Path.GetDirectoryName(path)!;
                Directory.Move(parent,parent + "-old");
                Directory.CreateDirectory(parent);
                break;
        }
        var before = Everything(bin);
        Assert.Equal(changed is "content" or "mode" ? "changed" : "archive",Said(await Own("reinstall",new { id,digest }),"refused"));
        Assert.Equal(before,Everything(bin));
        Assert.False(Directory.Exists(path));
    }
}
