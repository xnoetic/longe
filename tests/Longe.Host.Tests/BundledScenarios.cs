using System.Security.Cryptography;
using System.Text.Json;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

// F-13, S-46..S-48, A-91..A-94. What one build of Longe brings along, read by the product's own composition root:
// a workbench and, beside it, the application with a worker of AppWorkerScenarios, each signed by its own key.
// What the window does by itself is in tests/browser; here it is Launch.
public sealed partial class CenterScenarios
{
    private sealed record Edition(SignedBundle Desk, ECDsa DeskKey, SignedBundle Box, ECDsa BoxKey, byte[]? Program, params string[] Earlier)
    {
        internal string DeskId => "ai.longe.workbench@" + Fp(DeskKey);
        internal string BoxId => "test.box@" + Fp(BoxKey);
    }

    private string BoxFiles => Path.Combine(home,"bundled-test.box-v1","private");

    private SignedBundle Desk(ECDsa key, string version = "1.0.0") => Raw(JsonSerializer.Serialize(new ApplicationManifest(
        "ai.longe.workbench","工作台",version,"bundle","index.html",">=1.0.0 <2.0.0",["data.read","data.write"],
        Consumes:[Wants(Box,scope:["list","put"])]),DevelopmentProfile.Json),"index.html",key);

    private Edition Ships(ECDsa desk, WorkerShelf box, string version = "1.0.0", byte[]? program = null, params string[] earlier)
    {
        var bundle = Ship(box,version,program);
        return new(Desk(desk),desk,bundle,box.Publisher,box.Items[^1].Program,earlier);
    }

    private static Stream Json(object value) => new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(value,TestPackages.FixtureJson));

    private async Task<(HostRuntime Runtime, ApplicationCenter Center)> Host(Edition edition, StorageHealth? health = null, bool beside = true)
    {
        var services = new BuiltinServices(home,() => Json(new { publicKey=edition.DeskKey.ExportSubjectPublicKeyInfo(),bundle=edition.Desk,
                editor="",editorSignature=Array.Empty<byte>() }),health,
            supplies:beside ? [new(() => Json(new { publicKey=edition.BoxKey.ExportSubjectPublicKeyInfo(),bundle=edition.Box }),
                () => edition.Program == null ? null : new MemoryStream(edition.Program),() => Json(edition.Earlier),Box)] : []);
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home,runtime,services,health) { WorkerLimits=Quick,RestLimit=TimeSpan.FromMilliseconds(500) };
        await center.StartAsync();
        return (runtime,center);
    }

    // Opening Longe: the workbench first, then what the Host says may be installed without asking. Returns the keys.
    private static async Task<string[]> Launch(ApplicationCenter center, Edition edition)
    {
        var done = new List<string>();
        async Task Take(string key)
        {
            await center.ApplyAsync(Choose(center,key == AppKey(edition.DeskId) ? edition.Desk : edition.Box));
            done.Add(key);
        }
        if (center.State().Home is { Action:"prepare",Key:{ } first }) await Take(first);
        if (center.State().Home.Action == "open")
            foreach (var item in center.State().Bundled.Where(b => b.Prepare)) await Take(item.Key);
        return [..done];
    }

    private static BundledView Shelved(ApplicationCenter center, string key) => Assert.Single(center.State().Bundled,b => b.Key == key);

    // D-78, T-55, M15 #332. What this build really brings, started by the product's own composition root. The programs
    // are the signed ones in the repository, so a package that no longer fits them or this Host fails here, not at a first click.
    [Fact]
    public async Task A91_ThisBuildBringsTheWorkbenchAndAWorkingSkillLibrary()
    {
        const string library = "ai.longe.skills", shiye = "ai.longe.shiye", calendar = "ai.longe.calendar", whiteboard = "ai.longe.whiteboard", ledger = "ai.longe.ledger", github = "ai.longe.github";
        var services = new BuiltinServices(home);
        Assert.Equal([("ai.longe.workbench",true,false),(library,false,true),(shiye,false,true),(calendar,false,true),(whiteboard,false,true),(ledger,false,true),(github,false,true)],services.Included.Select(b =>
            (VerifiedPackage.Inspect(b.Bundle,b.PublicKey).Application!.PackageId,b.Home,b.Program != null)));
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home,runtime,services) { WorkerLimits=Quick };
        await center.StartAsync();
        await center.ApplyAsync(Choose(center,services.Included[0].Bundle));
        var prepared = center.State().Bundled.Where(b => b.Prepare).Select(b => b.Key).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(6,prepared.Count);
        await center.ApplyAsync(Choose(center,services.Included[1].Bundle));
        await center.ApplyAsync(Choose(center,services.Included[2].Bundle));
        await center.ApplyAsync(Choose(center,services.Included[3].Bundle));
        await center.ApplyAsync(Choose(center,services.Included[4].Bundle));
        await center.ApplyAsync(Choose(center,services.Included[5].Bundle));
        await center.ApplyAsync(Choose(center,services.Included[6].Bundle));
        var key = center.State().Applications.Single(a => a.Id == library).Key;
        var shiyeKey = center.State().Applications.Single(a => a.Id == shiye).Key;
        var calendarKey = center.State().Applications.Single(a => a.Id == calendar).Key;
        var boardKey = center.State().Applications.Single(a => a.Id == whiteboard).Key;
        var ledgerKey = center.State().Applications.Single(a => a.Id == ledger).Key;
        var githubKey = center.State().Applications.Single(a => a.Id == github).Key;
        Assert.Contains(key,prepared);
        Assert.Contains(shiyeKey,prepared);
        Assert.Contains(calendarKey,prepared);
        Assert.Contains(boardKey,prepared);
        Assert.Contains(ledgerKey,prepared);
        Assert.Contains(githubKey,prepared);
        Assert.Equal((true,false),(App(center,key).Running,App(center,key).Files));
        Assert.Equal((true,false),(App(center,shiyeKey).Running,App(center,shiyeKey).Files));
        Assert.Equal((true,false),(App(center,calendarKey).Running,App(center,calendarKey).Files));
        Assert.Equal((true,false),(App(center,boardKey).Running,App(center,boardKey).Files));
        Assert.Equal((true,false),(App(center,ledgerKey).Running,App(center,ledgerKey).Files));
        Assert.Equal((true,false),(App(center,githubKey).Running,App(center,githubKey).Files));

        var page = await Visit(center,key,ready:false);
        async Task<JsonElement> Call(string operation, object input) =>
            await center.CallWorkerAsync(page.Page,operation,JsonSerializer.SerializeToElement(input));
        var state = await Call("state",new { from=0 });
        Assert.Empty(state.GetProperty("skills").EnumerateArray());

        // A folder the owner points at. Nothing here looks into the home folder of whoever runs the tests.
        var folder = Directory.CreateDirectory(Path.Combine(home,"mine","weekly")).FullName;
        const string text = "---\nname: weekly\ndescription: 写周报时用。\n---\n先写结论。\n";
        File.WriteAllText(Path.Combine(folder,"SKILL.md"),text);
        var found = await Call("look",new { path=folder });
        await Call("import",new { source=found.GetProperty("source").GetString(),digest=found.GetProperty("digest").GetString(),
            enable=true,revision=state.GetProperty("revision") });
        var kept = Assert.Single((await Call("state",new { from=0 })).GetProperty("skills").EnumerateArray());
        Assert.Equal(("weekly","写周报时用。",true),(kept.GetProperty("name").GetString(),
            kept.GetProperty("description").GetString(),kept.GetProperty("enabled").GetBoolean()));
        // R-43, R-45. What it keeps lies in the folder of its own that this profile gives it, and can be taken out.
        Assert.True(App(center,key).Files);
        Assert.Contains(Directory.EnumerateFiles(Path.Combine(home,"bundled-" + library + "-v1"),"SKILL.md",SearchOption.AllDirectories),
            f => File.ReadAllText(f) == text);

        // M15 #332. Shiye Notes also comes wired by default (R-35) and answers via its worker with no page open.
        var wbKey = center.State().Applications.Single(a => a.Id == "ai.longe.workbench").Key;
        var shiyeProvider = Assert.Single(center.ResourceProviders(wbKey), p => p.AppKey == shiyeKey);
        Assert.True(shiyeProvider.Usable);
        Assert.True(shiyeProvider.HasWorker);
        Assert.True(shiyeProvider.IsBundled);
        var shiyePage = await Visit(center,shiyeKey,ready:false);
        var createdBook = await center.CallWorkerAsync(shiyePage.Page,"createBook",
            JsonSerializer.SerializeToElement(new { name="山谷书店",revision=0L }));
        Assert.Equal("山谷书店",createdBook.GetProperty("book").GetProperty("name").GetString());
        Assert.True(App(center,shiyeKey).Files);
        Assert.True(File.Exists(Path.Combine(home,"bundled-" + shiye + "-v1","private","index.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A91_TheOtherBundledApplicationFollowsTheWorkbenchOnce(bool existing)
    {
        using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var shelf = NewShelf();
        var edition = Ships(deskKey,shelf);
        var (desk,box) = (AppKey(edition.DeskId),AppKey(edition.BoxId));
        var host = await Host(edition,beside:!existing);
        HostState? before = null;
        if (existing)
        {
            // An owner who already works with it, before the edition that brings a second application.
            Assert.Equal([desk],await Launch(host.Center,edition));
            Assert.DoesNotContain(host.Center.State().Bundled,b => b.Key == box);
            var page = await host.Center.OpenAsync(desk);
            await host.Center.CallAsync(new(page.Key,page.Generation,page.Token,"data.write",new DraftEdit("第一章",0,page.Generation)));
            before = App(host.Center,desk).Installation;
            await Close(host);
            host = await Host(edition);
        }
        var center = host.Center;
        // Reading the state, the catalogue and starting install nothing. Nothing goes ahead of the workbench.
        center.Catalogue();
        Assert.Equal(existing ? 1 : 0,center.State().Applications.Length);
        Assert.Equal((existing ? "open" : "prepare",existing),(center.State().Home.Action,Shelved(center,box).Prepare));
        Assert.Equal("install",Shelved(center,box).Offer);
        Assert.False(Shelved(center,desk).Prepare);
        if (!existing)
        {
            await center.ApplyAsync(Choose(center,edition.Desk));
            Assert.True(Shelved(center,box).Prepare);
        }
        // Two windows. The second one is refused and changes nothing.
        var (first,second) = (Choose(center,edition.Box),Choose(center,edition.Box));
        Assert.Equal("applied",(await center.ApplyAsync(first)).Phase);
        await Assert.ThrowsAsync<HostError>(() => center.ApplyAsync(second));
        Assert.Equal((null,false),(Shelved(center,box).Offer,Shelved(center,box).Prepare));
        for (var start = 0; start < 3; start++)
        {
            Assert.Empty(await Launch(center,edition));
            Assert.Equal([1L,1L],new[] { desk,box }.Select(k => App(center,k).Installation.Revision!.Value));
            Assert.All(center.State().Applications,a => Assert.True(a.Running));
            await Close(host);
            host = await Host(edition);
            center = host.Center;
        }
        if (before != null)
        {
            var now = App(center,desk).Installation;
            Assert.Equal((before.Revision,before.Generation,before.Digest),(now.Revision,now.Generation,now.Digest));
            Assert.Equal("第一章",center.Export(desk).Text);
        }
        await Close(host);
    }

    [Theory]
    [InlineData("disable",null)]
    [InlineData("uninstall","reinstall")]
    public async Task A92_WhatItsOwnerStoppedStaysStopped(string action, string? offer)
    {
        using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var shelf = NewShelf();
        var edition = Ships(deskKey,shelf);
        var (desk,box) = (AppKey(edition.DeskId),AppKey(edition.BoxId));
        var host = await Host(edition);
        Assert.Equal([desk,box],await Launch(host.Center,edition));
        File.WriteAllText(Path.Combine(BoxFiles,"a.note"),"留着");
        await Do(host.Center,box,action);
        var next = Ships(deskKey,shelf,"1.1.0",SampleProgram("next"));
        foreach (var current in new[] { edition,edition,next })
        {
            await Close(host);
            host = await Host(current);
            Assert.Empty(await Launch(host.Center,current));
            Assert.Equal((offer,false),(Shelved(host.Center,box).Offer,Shelved(host.Center,box).Prepare));
        }
        if (action == "disable")
        {
            // R-1. A newer copy that came with Longe waits for its owner too.
            await Do(host.Center,box,"enable");
            Assert.Empty(await Launch(host.Center,next));
            Assert.Equal(("upgrade","1.0.0"),(Shelved(host.Center,box).Offer,App(host.Center,box).Installation.Version));
        }
        await Put(host.Center,next.Box);
        Assert.Equal((null,"1.1.0"),(Shelved(host.Center,box).Offer,App(host.Center,box).Installation.Version));
        Assert.Equal("留着",File.ReadAllText(Path.Combine(BoxFiles,"a.note")));
        await Close(host);
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("uninstall")]
    [InlineData("repair")]
    public async Task A92_NothingIsInstalledByItselfWithoutAnOpenWorkbench(string how)
    {
        using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var shelf = NewShelf();
        var edition = Ships(deskKey,shelf);
        var (desk,box) = (AppKey(edition.DeskId),AppKey(edition.BoxId));
        var host = await Host(edition);
        var first = Choose(host.Center,edition.Desk);
        if (how == "repair") first = first with { Trial=first.Trial! with { Ready=false } };
        await host.Center.ApplyAsync(first);
        if (how != "repair") await Do(host.Center,desk,how);
        for (var start = 0; start < 2; start++)
        {
            Assert.Equal("management",host.Center.State().Home.Action);
            Assert.Equal(("install",false),(Shelved(host.Center,box).Offer,Shelved(host.Center,box).Prepare));
            Assert.Empty(await Launch(host.Center,edition));
            await Close(host);
            host = await Host(edition);
        }
        // Its owner can still have it.
        await Put(host.Center,edition.Box);
        Assert.True(App(host.Center,box).Running);
        await Close(host);
    }

    [Theory]
    [InlineData("catalogue")]
    [InlineData("signature")]
    [InlineData("manifest")]
    [InlineData("program")]
    [InlineData("no program")]
    public async Task A93_ADamagedOneIsMissingAlone(string part)
    {
        using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var shelf = NewShelf();
        var whole = Ships(deskKey,shelf);
        var damaged = part switch
        {
            "catalogue" => whole with { Box=null! },
            "signature" => whole with { Box=whole.Desk },
            "manifest" => whole with { Box=Raw(whole.Box.Manifest.Replace("\"worker\"","\"workers\""),"box.html",shelf.Publisher) },
            "program" => whole with { Program=[..whole.Program!,0] },
            _ => whole with { Program=null }
        };
        var (desk,box) = (AppKey(whole.DeskId),AppKey(whole.BoxId));
        var host = await Host(damaged);
        Assert.Equal([desk],await Launch(host.Center,damaged));
        Assert.Equal([desk],host.Center.State().Bundled.Select(b => b.Key));
        Assert.Single(host.Center.Catalogue());
        Assert.Equal(("open",(string?)null),(host.Center.State().Home.Action,host.Center.State().Diagnostic));
        await host.Center.OpenAsync(desk);
        // The next build has it right.
        await Close(host);
        host = await Host(whole);
        Assert.Equal([box],await Launch(host.Center,whole));
        await Close(host);
    }

    [Fact]
    public async Task A93_AFailedInstallIsNotTriedAgainAndADamagedWorkbenchBringsNothing()
    {
        using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var shelf = NewShelf();
        var edition = Ships(deskKey,shelf);
        var (desk,box) = (AppKey(edition.DeskId),AppKey(edition.BoxId));
        var host = await Host(edition with { Desk=null! });
        Assert.Equal([box],host.Center.State().Bundled.Select(b => b.Key));
        Assert.Equal(("management",false),(host.Center.State().Home.Action,Shelved(host.Center,box).Prepare));
        await Close(host);

        host = await Host(edition);
        await host.Center.ApplyAsync(Choose(host.Center,edition.Desk));
        var choice = Choose(host.Center,edition.Box);
        await host.Center.ApplyAsync(choice with { Trial=choice.Trial! with { Ready=false } });
        for (var start = 0; start < 2; start++)
        {
            Assert.Empty(await Launch(host.Center,edition));
            Assert.Equal(("repair","restore"),(App(host.Center,box).Installation.State,Shelved(host.Center,box).Offer));
            Assert.Equal("open",host.Center.State().Home.Action);
            await Close(host);
            host = await Host(edition);
        }
        await Put(host.Center,edition.Box);
        Assert.True(App(host.Center,box).Running);
        await Close(host);
    }

    [Fact]
    public async Task A93_APausedStoreHoldsBothBack()
    {
        using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var shelf = NewShelf();
        var edition = Ships(deskKey,shelf);
        await using var health = new StorageHealth(home,new FakeVolume());
        var host = await Host(edition,health);
        health.Report(new DiskFull(),"applications");
        Assert.Empty(await Launch(host.Center,edition));
        Assert.False((await health.RecheckAsync()).AdmissionPaused);
        await host.Center.ApplyAsync(Choose(host.Center,edition.Desk));
        health.Report(new DiskFull(),"applications");
        Assert.Equal(("open",false),(host.Center.State().Home.Action,Shelved(host.Center,AppKey(edition.BoxId)).Prepare));
        Assert.False((await health.RecheckAsync()).AdmissionPaused);
        Assert.Equal([AppKey(edition.BoxId)],await Launch(host.Center,edition));
        await Close(host);
    }

    // R-9, R-44. A folder nobody can read may be the very application, under an earlier signature. So nothing is
    // installed without asking, and its owner still can.
    [Fact]
    public async Task A93_AnUnreadableProfileInstallsNothingByItself()
    {
        using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var shelf = NewShelf();
        var edition = Ships(deskKey,shelf);
        var box = AppKey(edition.BoxId);
        var host = await Host(edition);
        await host.Center.ApplyAsync(Choose(host.Center,edition.Desk));
        await Close(host);
        Directory.CreateDirectory(Path.Combine(home,"applications",new string('a',64)));
        host = await Host(edition);
        Assert.Equal(("open","PARTIAL"),(host.Center.State().Home.Action,host.Center.State().Diagnostic));
        Assert.Equal(("install",false),(Shelved(host.Center,box).Offer,Shelved(host.Center,box).Prepare));
        Assert.Empty(await Launch(host.Center,edition));
        await Put(host.Center,edition.Box);
        Assert.True(App(host.Center,box).Running);
        await Close(host);
    }

    // A-94. Both development keys may change at once, and more than once.
    [Theory]
    [InlineData("kept",true)]
    [InlineData("withdrawn",false)]
    [InlineData("wired again",true)]
    [InlineData("reinstalled",false)]
    public async Task A94_ANewDevelopmentKeyFindsTheFilesAndRespectsTheWiring(string before, bool wired)
    {
        using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var shelf = NewShelf();
        var edition = Ships(deskKey,shelf);
        var (desk,box) = (AppKey(edition.DeskId),AppKey(edition.BoxId));
        var host = await Host(edition);
        var center = host.Center;
        await Launch(center,edition);
        Assert.Equal("ok",await AskBox(center,await Visit(center,desk,ready:false),"put",new { name="a",text="留着" }));
        Assert.True(Row(center,desk).Default);
        if (before is "withdrawn" or "wired again") center.RevokeWiring(Between(center,desk,box,Box));
        if (before == "wired again") Confirm(center,desk,box,Box);
        if (before == "reinstalled")
        {
            await Do(center,box,"uninstall");
            await Put(center,edition.Box);
        }
        Assert.Equal(wired,Row(center,desk).Code == "OK");
        string[] gone = [edition.DeskId,edition.BoxId];
        using var nextDesk = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var nextShelf = NewShelf();
        using var lastShelf = NewShelf();
        foreach (var next in new[] { Ships(nextDesk,nextShelf,"1.0.0",null,gone),
            Ships(nextDesk,lastShelf,"1.0.0",null,[..gone,"test.box@" + Fp(nextShelf.Publisher)]) })
        {
            await Close(host);
            host = await Host(next);
            center = host.Center;
            var old = box;
            (desk,box) = (AppKey(next.DeskId),AppKey(next.BoxId));
            await Launch(center,next);
            Assert.Equal([..new[] { desk,box }.Order(StringComparer.Ordinal)],center.State().Applications.Select(a => a.Key));
            Assert.Null(center.State().Diagnostic);
            Assert.False(Directory.Exists(Path.Combine(home,"applications",old,"program")));
            Assert.True(Directory.Exists(Path.Combine(home,"applications",old)));
            Assert.Equal("留着",File.ReadAllText(Path.Combine(BoxFiles,"a.note")));
            Assert.True(App(center,box).Files);
            Assert.Equal(wired ? "留着" : "WIRING_MISSING",await AskBox(center,await Visit(center,desk,ready:false)));
        }
        await Close(host);
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("uninstall")]
    public async Task A94_WhatWasStoppedUnderTheEarlierKeyStaysStopped(string action)
    {
        using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var shelf = NewShelf();
        using var nextShelf = NewShelf();
        var edition = Ships(deskKey,shelf);
        var host = await Host(edition);
        await Launch(host.Center,edition);
        await Do(host.Center,AppKey(edition.BoxId),action);
        await Close(host);
        var next = Ships(deskKey,nextShelf,"1.0.0",null,edition.BoxId);
        host = await Host(next);
        Assert.Empty(await Launch(host.Center,next));
        var offered = Shelved(host.Center,AppKey(next.BoxId));
        Assert.Equal(("install",false),(offered.Offer,offered.Prepare));
        // The workbench is another package. That this one was stopped says nothing about it.
        Assert.Equal("open",host.Center.State().Home.Action);
        await Put(host.Center,next.Box);
        Assert.True(App(host.Center,AppKey(next.BoxId)).Running);
        await Close(host);
    }

    // R-45. The package ID alone opens nothing: the owner's own package of that name keeps its own partition.
    [Fact]
    public async Task A94_APackageFromAFileNeverGetsTheBundledFolder()
    {
        using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var shelf = NewShelf();
        var edition = Ships(deskKey,shelf);
        var services = new BuiltinServices(home,() => null,supplies:[new(() => Json(new
            { publicKey=shelf.Publisher.ExportSubjectPublicKeyInfo(),bundle=edition.Box }))]);
        Assert.Equal(Path.GetDirectoryName(BoxFiles),services.Place(home,edition.BoxId,"own"));
        Assert.Equal("own",services.Place(home,"test.box@" + Fp(author),"own"));
        Assert.Equal("own",services.Place(home,"test.other@" + Fp(shelf.Publisher),"own"));

        var host = await Host(edition);
        await Launch(host.Center,edition);
        File.WriteAllText(Path.Combine(BoxFiles,"a.note"),"随附的");
        var mine = await Put(host.Center,Wired("box",provides:[new(Box,Boxed)]));
        Assert.NotEqual(AppKey(edition.BoxId),mine);
        Assert.False(App(host.Center,mine).Files);
        await Assert.ThrowsAsync<HostError>(() => host.Center.ExportFilesAsync(mine,() => new MemoryStream()));
        // The workbench's wiring still goes to the one that came with Longe.
        Assert.Equal("随附的",await AskBox(host.Center,await Visit(host.Center,AppKey(edition.DeskId),ready:false)));
        await Close(host);
    }
}
