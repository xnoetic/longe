using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Longe.TestSupport;

namespace Longe.Skill.Worker.Tests;

/// <summary>
/// The skill library (semantics/skills, D-78, D-100) as Longe runs it: the manifest that ships, a signed package, the
/// real Host core and a real process, with a home folder of its own. <c>own</c> is what its page asks for, <c>wired</c>
/// what an application reads that the user wired to it. How starts, stops and failures are handled in general is in
/// tests/Longe.Host.Tests/AppWorkerScenarios.cs, the moved engine is in tests/Longe.Skill.Library.Local.Tests.
/// </summary>
public sealed partial class SkillLibraryTests : IAsyncLifetime
{
    private const string Library = "ai.longe.skills.library@1", Text = "把这周的提交整理成周报。\n";

    private readonly string root = Path.Combine(Path.GetTempPath(),"longe-skills-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly EnvironmentScope environment = new(nameof(SkillLibraryTests));
    private readonly Shelf shelf = new();
    private Dictionary<string,byte[]> program = [];
    private ApplicationCenter center = null!;
    private string library = "", reader = "";
    private WiringPage own = null!, wired = null!;

    private string User => Path.Combine(root,"user");
    private string Longe => Path.Combine(root,"longe");
    private string Private => Path.Combine(Longe,"applications",library,"private","library");
    private string[] Versions => Directory.GetDirectories(Path.Combine(Private,"revisions"));

    private sealed class Shelf : IApplicationServices
    {
        internal List<BundledPackage> Items { get; } = [];
        public IReadOnlyList<BundledPackage> Included => Items;
        public IScopedServices Bind(ServiceBinding binding) => throw new InvalidOperationException("No application here has services.");
        public string? Export(AppOwner owner) => null;
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(User);
        // What the library looks through. Nothing of whoever runs this test is in it.
        environment.Set("HOME",User).Set("XDG_CONFIG_HOME",null).Set("CODEX_HOME",null).Set("CLAUDE_CONFIG_DIR",null);
        DevelopmentProfile.InitializeHost(Longe);
        program = Directory.GetFiles(Path.Combine(Repository,"runtime/reuse/src/Longe.Skill.Worker/bin",TestBuildConfiguration.Name,"net10.0"),"*.dll")
            .ToDictionary(f => Path.GetFileName(f),File.ReadAllBytes);
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes,ZipArchiveMode.Create,leaveOpen:true))
            foreach (var (name,content) in program)
            {
                using var target = zip.CreateEntry(name).Open();
                target.Write(content);
            }
        var archive = bytes.ToArray();
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(Repository,"apps/skills/longe-plugin.json")))!;
        manifest["worker"]!["digest"] = Convert.ToHexStringLower(SHA256.HashData(archive));
        var packages = new[]
        {
            Ship(manifest.ToJsonString(),"index.html",archive),
            Ship(JsonSerializer.Serialize(new ApplicationManifest("dev.longe.skills.reader","技能读者","1.0.0","bundle","reader.html",">=1.0.0 <2.0.0",
                [],Consumes:[new(Library,["list","read"],"one")]),DevelopmentProfile.Json),"reader.html",null)
        };
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        center = new ApplicationCenter(Longe,runtime,shelf);
        await center.StartAsync();
        library = await Install(packages[0]);
        reader = await Install(packages[1]);
        center.ConfirmWiring(new WiringChange(reader,library,Library,Installed(reader).Revision!.Value,Installed(library).Revision!.Value));
        (own,wired) = (await Visit(library),await Visit(reader));
    }

    public async Task DisposeAsync()
    {
        await center.DisposeAsync();
        publisher.Dispose();
        environment.Dispose();
        Directory.Delete(root,recursive:true);
    }

    private static string Repository => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../../.."));

    private SignedBundle Ship(string manifest, string entry, byte[]? archive)
    {
        var bytes = PluginArtifactArchive.Encode(LocalContentSnapshot.FromFiles(new Dictionary<string,byte[]>
        {
            [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(manifest),
            [entry] = "<!doctype html><html><body></body></html>"u8.ToArray()
        }));
        var signature = publisher.SignData(bytes,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var bundle = new SignedBundle(manifest,Convert.ToBase64String(signature),Archive:Convert.ToBase64String(bytes));
        shelf.Items.Add(new BundledPackage(publisher.ExportSubjectPublicKeyInfo(),"Longe",bundle,Program:archive));
        return bundle;
    }

    private async Task<string> Install(SignedBundle package)
    {
        var view = center.Inspect(package);
        var choice = new Decision(view.Key,new Command(Guid.NewGuid().ToString("N"),view.Action,view.Revision,view.Generation,view.Digest),package,view.Seal);
        Assert.Equal("applied",(await center.ApplyAsync(choice with { Trial=new TrialResult(center.PrepareTrial(choice).Stamp,true) })).Phase);
        return view.Key;
    }

    private HostState Installed(string key) => Assert.Single(center.State().Applications,a => a.Key == key).Installation;

    private async Task Do(string key, string action)
    {
        var now = Installed(key);
        var choice = Assert.Single(now.Actions,a => a.Action == action && a.Allowed);
        var decision = new Decision(key,new Command(Guid.NewGuid().ToString("N"),action,now.Revision!.Value,now.Generation!.Value,choice.Digest));
        if (action == "enable") decision = decision with { Trial=new TrialResult(center.PrepareTrial(decision).Stamp,true) };
        Assert.Equal("applied",(await center.ApplyAsync(decision)).Phase);
    }

    private async Task<WiringPage> Visit(string key)
    {
        var opened = await center.OpenAsync(key);
        return center.AttendWiring(key,opened.Generation,opened.Token,_ => Assert.Fail("Its page was asked."));
    }

    private Task<JsonElement> Own(string operation, object input) => center.CallWorkerAsync(own,operation,JsonSerializer.SerializeToElement(input));
    private Task<JsonElement> Wired(string operation, object input) => center.CallWiringAsync(wired,Library,operation,JsonSerializer.SerializeToElement(input),null);

    private static string? Said(JsonElement answer, string field) => answer.TryGetProperty(field,out var value) ? value.GetString() : null;

    private async Task<(long Revision,JsonElement[] Skills)> Kept()
    {
        var (rows,revision) = (new List<JsonElement>(),0L);
        for (int? from = 0; from != null;)
        {
            var page = await Own("state",new { from });
            revision = page.GetProperty("revision").GetInt64();
            rows.AddRange(page.GetProperty("skills").EnumerateArray());
            from = page.TryGetProperty("next",out var next) ? next.GetInt32() : null;
        }
        return (revision,[..rows]);
    }

    private async Task<JsonElement> Kept(string name) => Assert.Single((await Kept()).Skills,s => Said(s,"name") == name);

    // What the workbench would list (excluding bundled library skills for existing user-import assertions).
    private async Task<string[]> Offered() =>
        (await Wired("list",new { from=0 })).GetProperty("skills").EnumerateArray()
            .Where(s => Said(s,"name") is not ("灯下排版" or "skills-creator"))
            .Select(s => Said(s,"name") + " " + Said(s,"version")).ToArray();

    private async Task<JsonElement[]> OfferedAll() =>
        (await Wired("list",new { from=0 })).GetProperty("skills").EnumerateArray().ToArray();

    private async Task<string?> Change(string operation, string id, string? digest = null, long? revision = null)
    {
        revision ??= (await Kept()).Revision;
        return Said(await Own(operation,digest == null ? new { id,revision } : new { id,digest,revision }),"refused");
    }

    private async Task<string?> Import(string folder, bool enable = true)
    {
        var seen = await Own("look",new { path=folder });
        return Said(seen,"refused") ?? Said(await Own("import",
            new { source=Said(seen,"source"),digest=Said(seen,"digest"),enable,revision=(await Kept()).Revision }),"refused");
    }

    private string Put(string folder, string name = "写周报", string body = Text, string version = "1.0", string description = "把一周的提交整理成周报")
    {
        var path = Path.Combine(User,folder);
        Directory.CreateDirectory(Path.Combine(path,"scripts"));
        File.WriteAllText(Path.Combine(path,"SKILL.md"),$"---\nname: {name}\ndescription: {description}\nmetadata:\n  version: \"{version}\"\n---\n# 写周报\n\n{body}");
        File.WriteAllText(Path.Combine(path,"scripts","collect.sh"),"git log --since=monday\n");
        File.WriteAllText(Path.Combine(path,"scripts","render.py"),"print('周报')\n");
        return path;
    }

    private async Task<string> Read(string operation, Func<int,object> input, Func<string,object,Task<JsonElement>> ask)
    {
        var text = new StringBuilder();
        for (int? from = 0; from != null;)
        {
            var piece = await ask(operation,input(from.Value));
            text.Append(Said(piece,"text"));
            from = piece.TryGetProperty("next",out var next) ? next.GetInt32() : null;
        }
        return text.ToString();
    }

    private static Dictionary<string,string> Everything(string folder) => Directory.GetFiles(folder,"*",SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(folder,f),f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))) + File.GetLastWriteTimeUtc(f).Ticks);

    [Fact]
    public async Task A1_S1_A_skill_from_this_computer_is_looked_at_and_taken_in_and_its_folder_stays_as_it_is()
    {
        var folder = Put(".claude/skills/weekly-report");
        var before = Everything(folder);
        var scan = await Own("scan",new { from=0 });
        var row = Assert.Single(scan.GetProperty("skills").EnumerateArray());
        Assert.Equal(("写周报","把一周的提交整理成周报","Claude","~/.claude/skills/weekly-report"),
            (Said(row,"name"),Said(row,"description"),row.GetProperty("tools")[0].GetString(),row.GetProperty("places")[0].GetString()));
        Assert.Empty(scan.GetProperty("issues").EnumerateArray());

        // Quotes, an address, the document itself or a path from the own folder: all of these get pasted.
        var seen = await Own("look",new { path=Said(row,"source") });
        foreach (var typed in new[] { "'~/.claude/skills/weekly-report'",new Uri(folder).AbsoluteUri,Path.Combine(folder,"SKILL.md")," " + folder + "/ " })
            Assert.Equal(seen.GetRawText(),(await Own("look",new { path=typed })).GetRawText());
        Assert.Equal(("写周报","1.0",2),(Said(seen,"name"),Said(seen,"version"),seen.GetProperty("others").GetInt32()));
        Assert.Equal(File.ReadAllText(Path.Combine(folder,"SKILL.md")),await Read("text",from => new { digest=Said(seen,"digest"),from },Own));
        Assert.Empty((await Kept()).Skills);
        Assert.Empty(await Offered());

        Assert.Null(await Import(folder));
        var kept = Assert.Single((await Kept()).Skills);
        Assert.True(kept.GetProperty("enabled").GetBoolean());
        Assert.Equal((Said(seen,"digest"),"~/.claude/skills/weekly-report",2),(Said(kept,"digest"),Said(kept,"place"),kept.GetProperty("others").GetInt32()));
        Assert.Equal(before,Everything(folder));
        Assert.Equal("known",Said((await Own("scan",new { from=0 })).GetProperty("skills")[0],"known"));
        Assert.Equal("known",await Import(folder));

        // R-2, R-7. The workbench reads the instructions without the head, and nothing of the other files.
        Assert.Equal(["写周报 1.0"],await Offered());
        var (id,digest,revision) = (Said(kept,"id"),Said(kept,"digest"),(await Kept()).Revision);
        Assert.Equal("# 写周报\n\n" + Text,await Read("read",from => new { id,digest,revision,from },Wired));
        Assert.Equal(2,(await Wired("read",new { id,digest,revision,from=0 })).GetProperty("others").GetInt32());
        foreach (var operation in new[] { "state","scan","import","remove" })
            Assert.Equal("INTERFACE_NOT_DECLARED",(await Assert.ThrowsAsync<HostError>(() => Wired(operation,new { }))).Code);
        var loaded = AssemblyLoadContext.All.SelectMany(c => c.Assemblies).Select(a => a.GetName().Name).ToHashSet();
        Assert.Contains("Longe.Core",loaded);
        // Longe reads its own files with these two. Nothing else that came in the program is here.
        Assert.Equal(["Longe.LocalStorage","YamlDotNet"],
            program.Keys.Select(n => Path.GetFileNameWithoutExtension(n)).Where(loaded.Contains).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A2_The_names_of_the_skills_that_come_with_the_workbench_are_not_free()
    {
        // Read from the skills themselves, so a renamed one is noticed here.
        var names = Directory.GetDirectories(Path.Combine(Repository,".agents/skills")).Select(d => File.ReadAllLines(Path.Combine(d,"SKILL.md")))
            .SelectMany(lines => new[] { lines.First(l => l.StartsWith("name: "))[6..],lines.First(l => l.StartsWith("# "))[2..] }).ToArray();
        Assert.Equal(6,names.Length);
        foreach (var name in names.Append("Longe-Find-Holes"))
        {
            var folder = Put("mine",name);
            Assert.Equal("bundled",Said(await Own("look",new { path=folder }),"taken"));
            Assert.Equal("bundled",await Import(folder));
        }
        Assert.Equal(0,(await Kept()).Revision);
    }

    [Fact]
    public async Task A3_A14_What_may_not_come_in_is_refused_with_its_reason()
    {
        async Task Refused(string reason, Action<string> spoil)
        {
            var folder = Put("spoilt");
            spoil(folder);
            Assert.Equal(reason,Said(await Own("look",new { path=folder }),"refused"));
            Assert.Equal(reason,Said(await Own("import",new { source=folder,digest=new string('0',64),enable=true,revision=0 }),"refused"));
            Directory.Delete(folder,recursive:true);
        }
        void Head(string folder, string head) => File.WriteAllText(Path.Combine(folder,"SKILL.md"),"---\n" + head + "\n---\n正文\n");

        await Refused("link",folder => File.CreateSymbolicLink(Path.Combine(folder,"keys"),Path.Combine(User,".ssh")));
        await Refused("size",folder => { using var big = File.Create(Path.Combine(folder,"model.bin")); big.SetLength(8 * 1024 * 1024 + 1); });
        await Refused("size",folder => { for (var i = 0; i < 1025; i++) File.WriteAllText(Path.Combine(folder,"scripts",i + ".txt"),""); });
        await Refused("absent",folder => File.Delete(Path.Combine(folder,"SKILL.md")));
        await Refused("undeclared",folder => Head(folder,"name: 写周报"));
        await Refused("undeclared",folder => Head(folder,"description: 没有名称"));
        await Refused("undeclared",folder => File.WriteAllText(Path.Combine(folder,"SKILL.md"),"# 写周报\n"));
        await Refused("malformed",folder => Head(folder,"name: [写周报"));
        await Refused("malformed",folder => File.WriteAllBytes(Path.Combine(folder,"SKILL.md"),[0xff,0xfe,0x00]));
        await Refused("long",folder => File.AppendAllText(Path.Combine(folder,"SKILL.md"),new string('a',128 * 1024)));
        await Refused("name",folder => Head(folder,$"name: {new string('长',65)}\ndescription: 太长"));
        await Refused("name",folder => Head(folder,"name: 写\u200b周报\ndescription: 夹着看不见的字符"));
        Assert.Equal("gone",Said(await Own("look",new { path=Path.Combine(User,"nowhere") }),"refused"));
        Assert.Equal("absent",Said(await Own("look",new { path="~" }),"refused"));
        // Somebody points at a folder with everything in it. That there is no document says more than that it is too big.
        await Refused("absent",folder =>
        {
            File.Delete(Path.Combine(folder,"SKILL.md"));
            for (var i = 0; i < 1025; i++) File.WriteAllText(Path.Combine(folder,"scripts",i + ".txt"),"");
        });
        Assert.Equal(0,(await Kept()).Revision);
        Assert.Null(await Import(Put("fine",new string('长',64))));
    }

    [Fact]
    public async Task A4_A5_One_skill_linked_into_several_places_is_one_row_and_projects_are_not_looked_through()
    {
        var folder = Put(".agents/skills/weekly-report");
        foreach (var tool in new[] { ".claude",".codex" })
        {
            Directory.CreateDirectory(Path.Combine(User,tool,"skills"));
            Directory.CreateSymbolicLink(Path.Combine(User,tool,"skills","weekly-report"),folder);
        }
        Directory.CreateSymbolicLink(Path.Combine(User,".codex/skills/nowhere"),Path.Combine(User,"nowhere"));
        Put("work/site/.agents/skills/deploy","发布网站");
        Directory.CreateDirectory(Path.Combine(User,".claude/skills/broken"));
        File.WriteAllText(Path.Combine(User,".claude/skills/broken/SKILL.md"),"---\nname: [\n---\n");

        var scan = await Own("scan",new { from=0 });
        var row = Assert.Single(scan.GetProperty("skills").EnumerateArray());
        Assert.Equal(["Universal","Claude","Codex"],row.GetProperty("tools").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(["~/.claude/skills/broken malformed","~/.codex/skills/nowhere unreadable"],
            scan.GetProperty("issues").EnumerateArray().Select(i => Said(i,"place") + " " + Said(i,"kind")).Order(StringComparer.Ordinal));
        Assert.Null(await Import(Path.Combine(User,".claude/skills/weekly-report")));
        Assert.Equal("~/.agents/skills/weekly-report",Said(await Kept("写周报"),"place"));
        Assert.Equal(["写周报 1.0"],await Offered());
    }

    [Fact]
    public async Task A7_A15_A16_An_update_is_shown_first_then_taken_and_can_be_undone()
    {
        var folder = Put("weekly-report");
        Assert.Null(await Import(folder));
        var first = await Kept("写周报");
        var id = Said(first,"id")!;
        var same = await Own("check",new { id });
        Assert.Equal(Said(first,"digest"),Said(same,"digest"));

        Put("weekly-report",version:"1.1",body:"把这周的提交整理成周报。\n只写做完的。\n");
        File.Delete(Path.Combine(folder,"scripts/render.py"));
        File.WriteAllText(Path.Combine(folder,"style.md"),"短句。\n");
        var next = await Own("check",new { id });
        string Files(string field) => string.Join(' ',next.GetProperty(field).EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(("1.1",0),(Said(next,"version"),next.GetProperty("more").GetInt32()));
        Assert.Equal(("style.md","scripts/render.py",""),(Files("added"),Files("removed"),Files("changed")));
        Assert.Contains("只写做完的。",await Read("text",from => new { digest=Said(next,"digest"),from },Own));
        Assert.DoesNotContain("只写做完的。",await Read("text",from => new { digest=Said(first,"digest"),from },Own));
        Assert.Equal(["写周报 1.0"],await Offered());

        // It changed again after it was shown. Neither an update nor an import takes what nobody saw.
        File.AppendAllText(Path.Combine(folder,"style.md"),"不用感叹号。\n");
        Assert.Equal("changed",await Change("update",id,Said(next,"digest")));
        Assert.Equal(first.GetRawText(),(await Kept("写周报")).GetRawText());
        next = await Own("check",new { id });
        Assert.Null(await Change("update",id,Said(next,"digest")));
        Assert.Equal(["写周报 1.1"],await Offered());
        var updated = await Kept("写周报");
        Assert.Equal((Said(first,"digest"),"1.0"),(Said(updated.GetProperty("previous"),"digest"),Said(updated.GetProperty("previous"),"version")));

        Assert.Null(await Change("rollback",id));
        Assert.Equal(["写周报 1.0"],await Offered());
        Assert.Equal("1.1",Said((await Kept("写周报")).GetProperty("previous"),"version"));
        Assert.Null(await Change("rollback",id));

        // Twice more, then a new process: the two that can be used are all that is left.
        foreach (var version in new[] { "1.2","1.3" })
        {
            Put("weekly-report",version:version);
            Assert.Null(await Change("update",id,Said(await Own("check",new { id }),"digest")));
        }
        Assert.Equal(4,Versions.Length);
        await Do(library,"disable");
        await Do(library,"enable");
        own = await Visit(library);
        var last = await Kept("写周报");
        Assert.Equal(("1.3","1.2"),(Said(last,"version"),Said(last.GetProperty("previous"),"version")));
        for (var waited = Stopwatch.StartNew(); Versions.Length != 2; await Task.Delay(20)) Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20));
        Assert.Null(await Change("rollback",id));

        var changed = Put("other","另一份");
        var seen = await Own("look",new { path=changed });
        File.AppendAllText(Path.Combine(changed,"SKILL.md"),"看过以后又加了一行\n");
        Assert.Equal("changed",Said(await Own("import",new { source=Said(seen,"source"),digest=Said(seen,"digest"),enable=true,revision=(await Kept()).Revision }),"refused"));
        Assert.Single((await Kept()).Skills);
    }

    [Fact]
    public async Task A8_Without_its_folder_a_skill_stays_as_it_is()
    {
        var folder = Put("weekly-report");
        Assert.Null(await Import(folder));
        var before = await Kept("写周报");
        Directory.Delete(folder,recursive:true);
        Assert.Equal("gone",Said(await Own("check",new { id=Said(before,"id") }),"refused"));
        Assert.Equal("gone",await Change("update",Said(before,"id")!,Said(before,"digest")));
        Assert.Equal(before.GetRawText(),(await Kept("写周报")).GetRawText());
        Assert.Equal(["写周报 1.0"],await Offered());
    }

    [Fact]
    public async Task A11_Set_aside_it_is_gone_from_the_workbench_and_comes_back_as_it_was()
    {
        var folder = Put("weekly-report");
        Assert.Null(await Import(folder));
        var id = Said(await Kept("写周报"),"id")!;
        Put("weekly-report",version:"1.1");
        Assert.Null(await Change("update",id,Said(await Own("check",new { id }),"digest")));
        var before = await Kept("写周报");
        Assert.Null(await Change("remove",id));
        Assert.Empty(await Offered());
        Assert.Equal("removed",await Import(folder));
        Assert.Equal(before.GetRawText().Replace("\"removed\":false","\"removed\":true"),(await Kept("写周报")).GetRawText());
        Assert.Null(await Change("restore",id));
        Assert.Equal(before.GetRawText(),(await Kept("写周报")).GetRawText());
        Assert.Equal(["写周报 1.1"],await Offered());

        await Do(library,"uninstall");
        library = await Install(shelf.Items[0].Bundle);
        own = await Visit(library);
        Assert.Equal(before.GetRawText(),(await Kept("写周报")).GetRawText());
        Assert.Null(await Change("rollback",id));
    }

    [Fact]
    public async Task A13_Two_of_the_same_name_are_never_there_at_once()
    {
        var (one,other) = (Put("one"),Put("other"));
        Assert.Null(await Import(one));
        var first = Said(await Kept("写周报"),"id")!;
        var seen = await Own("look",new { path=other });
        Assert.Equal(("taken","~/one"),(Said(seen,"taken"),Said(seen,"detail")));
        Assert.Equal("taken",await Import(other));

        Assert.Null(await Change("remove",first));
        Assert.Null(await Import(other));
        var refused = await Own("restore",new { id=first,revision=(await Kept()).Revision });
        Assert.Equal(("taken","~/other"),(Said(refused,"refused"),Said(refused,"detail")));
        Assert.Equal(["写周报 1.0"],await Offered());
        var second = Said(Assert.Single((await Kept()).Skills,s => !s.GetProperty("removed").GetBoolean()),"id")!;
        Assert.Null(await Change("remove",second));
        Assert.Null(await Change("restore",first));

        // A new version may bring a new name, and going back brings the old one.
        Assert.Null(await Import(Put("third","整理纪要")));
        Put("one","整理纪要",version:"2.0");
        var next = await Own("check",new { id=first });
        Assert.Equal("taken",await Change("update",first,Said(next,"digest")));
        Put("one","周报助手",version:"2.0");
        Assert.Null(await Change("update",first,Said(await Own("check",new { id=first }),"digest")));
        Assert.Null(await Change("restore",second));
        Assert.Equal("taken",await Change("rollback",first));
        Assert.Equal(["写周报 1.0","周报助手 2.0","整理纪要 1.0"],(await Offered()).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // A-21. An already running worker must notice damage too.
    public async Task A17_A_damaged_skill_is_not_handed_on_and_can_be_taken_again(bool restart)
    {
        var folder = Put("weekly-report");
        Assert.Null(await Import(folder));
        var id = Said(await Kept("写周报"),"id")!;
        Put("weekly-report",version:"1.1");
        Assert.Null(await Change("update",id,Said(await Own("check",new { id }),"digest")));
        var kept = await Kept("写周报");
        Assert.Equal(["写周报 1.1"],await Offered());
        if (restart) await Do(library,"disable");
        foreach (var version in Versions)
            if (File.ReadAllText(Path.Combine(version,"SKILL.md")).Contains("1.1")) File.AppendAllText(Path.Combine(version,"scripts/collect.sh"),"changed after first read\n");
        if (restart)
        {
            await Do(library,"enable");
            own = await Visit(library);
        }
        Assert.Empty(await Offered());
        var broken = await Kept("写周报");
        Assert.True(broken.GetProperty("broken").GetBoolean());
        Assert.False((await Wired("read",new { id,digest=Said(kept,"digest"),revision=(await Kept()).Revision,from=0 })).GetProperty("current").GetBoolean());
        Assert.Null(await Change("disable",id));
        Assert.Equal("broken",await Change("enable",id));

        // The folder did not change. It is taken again all the same.
        var there = await Own("check",new { id });
        Assert.Equal(Said(kept,"digest"),Said(there,"digest"));
        Assert.Null(await Change("update",id,Said(there,"digest")));
        Assert.Null(await Change("enable",id));
        Assert.Equal(["写周报 1.1"],await Offered());
        Assert.Equal(kept.GetProperty("previous").GetRawText(),(await Kept("写周报")).GetProperty("previous").GetRawText());

        // R-3. A list that cannot be read is said to be that, and stays as it is.
        await Do(library,"disable");
        File.WriteAllText(Path.Combine(Private,"registry.json"),"{");
        await Do(library,"enable");
        own = await Visit(library);
        Assert.Equal("registry",Said(await Own("state",new { from=0 }),"refused"));
        Assert.Equal("PROVIDER_FAILED",(await Assert.ThrowsAsync<HostError>(() => Wired("list",new { from=0 }))).Code);
        Assert.Equal(("{",3),(File.ReadAllText(Path.Combine(Private,"registry.json")),Versions.Length));
    }

    [Fact]
    public async Task A18_R5_Every_change_ends_what_was_read_before()
    {
        Assert.Null(await Import(Put("weekly-report")));
        var id = Said(await Kept("写周报"),"id")!;
        async Task<bool> Current(string digest, long revision) =>
            (await Wired("read",new { id,digest,revision,from=0 })).GetProperty("current").GetBoolean();
        async Task Ends(string operation, string? target = null)
        {
            var (revision,kept) = ((await Kept()).Revision,await Kept("写周报"));
            Assert.Null(await Change(operation,id,target));
            Assert.False(await Current(Said(kept,"digest")!,revision));
            // The window that still shows what was there before does nothing.
            Assert.Equal("stale",await Change("remove",id,revision:revision));
        }

        Assert.True(await Current(Said(await Kept("写周报"),"digest")!,(await Kept()).Revision));
        await Ends("disable");
        // Not even the revision in force reads a skill that is not enabled.
        Assert.False(await Current(Said(await Kept("写周报"),"digest")!,(await Kept()).Revision));
        await Ends("enable");
        await Ends("remove");
        await Ends("restore");
        Put("weekly-report",version:"1.1");
        await Ends("update",Said(await Own("check",new { id }),"digest"));
        await Ends("rollback");
        Assert.True(await Current(Said(await Kept("写周报"),"digest")!,(await Kept()).Revision));

        // Two windows at the same moment: one of them did it.
        var now = (await Kept()).Revision;
        var both = await Task.WhenAll(Change("disable",id,revision:now),Change("remove",id,revision:now));
        Assert.Equal([null,"stale"],both.Order());
        Assert.Equal(now + 1,(await Kept()).Revision);
    }

    [Fact]
    public async Task Long_texts_and_many_skills_come_in_pieces()
    {
        // Every kind of character JSON treats differently. Then pairs only: the first piece would end between two halves.
        var mixed = string.Concat(Enumerable.Range(0,3000).Select(i => $"第{i}行 \"引号\" \\ \t 🧭{(char)(1 + i % 8)}\n"));
        foreach (var (name,body) in new[] { ("各种字符",mixed),("成对字符",string.Concat(Enumerable.Repeat("🧭",24_000))) })
        {
            Assert.InRange(Encoding.UTF8.GetByteCount(body),64 * 1024,127 * 1024);
            Assert.Null(await Import(Put(name,name,body)));
            var kept = await Kept(name);
            var (id,digest,revision) = (Said(kept,"id"),Said(kept,"digest"),(await Kept()).Revision);
            Assert.Equal("# 写周报\n\n" + body,await Read("read",from => new { id,digest,revision,from },Wired));
            Assert.EndsWith(body,await Read("text",from => new { digest,from },Own));
        }

        for (var i = 0; i < 90; i++) Put($".claude/skills/s{i:00}","技能" + i,description:string.Concat(Enumerable.Repeat("说明很长。",80)));
        var names = new List<string?>();
        for (int? from = 0; from != null;)
        {
            var page = await Own("scan",new { from });
            names.AddRange(page.GetProperty("skills").EnumerateArray().Select(s => Said(s,"name")));
            from = page.TryGetProperty("next",out var next) ? next.GetInt32() : null;
        }
        Assert.Equal(Enumerable.Range(0,90).Select(i => "技能" + i),names);
        foreach (var i in Enumerable.Range(0,90)) Assert.Null(await Import($"~/.claude/skills/s{i:00}"));
        Assert.Equal(92,(await Kept()).Skills.Length);
        var offered = new List<string?>();
        for (int? from = 0; from != null;)
        {
            var page = await Wired("list",new { from });
            offered.AddRange(page.GetProperty("skills").EnumerateArray().Select(s => Said(s,"name")));
            from = page.TryGetProperty("next",out var next) ? next.GetInt32() : null;
        }
        Assert.Equal(94,offered.Distinct().Count());
    }

    [Fact]
    public async Task A23_A24_S6_Bundled_dengxia_typeset_skill_is_offered_by_default_toggleable_and_reserved()
    {
        // Fresh library offers bundled 灯下排版 without writing any files into its private directory.
        Assert.False(Directory.Exists(Private));
        var state = await Own("state",new { from=0 });
        var bundled = Assert.Single(state.GetProperty("bundled").EnumerateArray(),b => Said(b,"name") == "灯下排版");
        var id = Said(bundled,"id")!;
        var digest = Said(bundled,"digest")!;
        Assert.Equal(64,id.Length);
        Assert.True(id.All(char.IsAsciiHexDigitLower));
        Assert.Equal("灯下排版",Said(bundled,"name"));
        Assert.True(bundled.GetProperty("enabled").GetBoolean());

        var offered = Assert.Single(await OfferedAll(),b => Said(b,"id") == id);
        Assert.Equal((id,"灯下排版",digest),(Said(offered,"id"),Said(offered,"name"),Said(offered,"digest")));

        var rev0 = state.GetProperty("revision").GetInt64();
        var body = await Read("read",from => new { id,digest,revision=rev0,from },Wired);
        Assert.Contains("typeset_manuscript",body);
        Assert.Contains("propose_resource_write",body);
        Assert.Contains("longe://dengxia/",body);
        Assert.Contains("绝不等于发布同意",body);

        // User-imported folders cannot collide with bundled skill names.
        foreach (var reserved in new[] { "灯下排版","dengxia-typeset","DENGXIA-TYPESET" })
        {
            var clash = Put("clash-" + reserved,reserved);
            Assert.Equal("bundled",Said(await Own("look",new { path=clash }),"taken"));
            Assert.Equal("bundled",await Import(clash));
            Directory.Delete(clash,recursive:true);
        }

        // Disabling removes it from Workbench list and invalidates prior revision; re-enabling restores it.
        Assert.Null(await Change("disable",id,revision:rev0));
        Assert.Equal("skills-creator",Said(Assert.Single(await OfferedAll()),"name"));
        Assert.False((await Wired("read",new { id,digest,revision=rev0,from=0 })).GetProperty("current").GetBoolean());

        var rev1 = (await Own("state",new { from=0 })).GetProperty("revision").GetInt64();
        Assert.Equal(rev0 + 1,rev1);
        Assert.Null(await Change("enable",id,revision:rev1));
        Assert.Equal(2,(await OfferedAll()).Length);
    }

    [Fact]
    public async Task A30_Only_an_explicit_confirmation_keeps_the_previewed_skill()
    {
        const string markdown = "---\nname: weekly-log\ndescription: Collect a weekly log\n---\n# Weekly log\n";
        var summary = await Own("summary",new {});
        var revision = summary.GetProperty("revision").GetInt64();
        var preview = await Own("previewDraft",new { markdown });
        var digest = Said(preview,"digest")!;
        Assert.Empty((await Kept()).Skills);
        Assert.Equal("changed",Said(await Own("importDraft",new { markdown=markdown+"changed",digest,enable=true,revision }),"refused"));
        Assert.Empty((await Kept()).Skills);
        var kept = await Own("importDraft",new { markdown,digest,enable=true,revision });
        Assert.Equal(1,kept.GetProperty("count").GetInt32());
        Assert.True((await Kept("weekly-log")).GetProperty("draft").GetBoolean());
        Assert.Contains(await OfferedAll(),s => Said(s,"name") == "weekly-log");
        Assert.Equal("known",Said(await Own("previewDraft",new { markdown }),"known"));
    }
}
