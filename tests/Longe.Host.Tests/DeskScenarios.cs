using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Longe.Agent;
using Longe.Core;
using Longe.PluginArtifacts;
using Xunit;

namespace Longe.Host.Tests;

// D-101, R-46..R-49. The desk at the Host boundary, with real signatures, archives and records. The UI half is in tests/browser.
public sealed partial class CenterScenarios
{
    private static readonly string Shelf = Path.Combine(AppContext.BaseDirectory,"web","shelf");
    // A-49, A-101. Startup ignores the obsolete switch file. Reading availability is not a write.
    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("""{"enabled":true,"closing":[]}""")]
    [InlineData("""{"enabled":false,"closing":[]}""")]
    public async Task A101_IgnoresLegacySettingAndLeavesStoppedApplicationsAlone(string? content)
    {
        KeepKey();
        var (runtime,center) = await Open();
        var diary = await Install(center,Make("diary"));
        await center.ApplyAsync(Request(center,diary,"disable"));
        var before = App(center,diary).Installation;
        await Close((runtime,center));
        var legacy = Path.Combine(home,"developer-mode.json");
        Assert.False(File.Exists(legacy));
        if (content != null) File.WriteAllText(legacy,content);
        (runtime,center) = await Open();
        Assert.True(center.PackState().Available);
        Assert.Equal(Fp(author),center.PackState().Fingerprint);
        Assert.Equal("install",(await center.PackAsync(new PackRequest(Path.Combine(Shelf,"notes")))).Preview.Action);
        var after = App(center,diary).Installation;
        Assert.Equal(("disabled",before.Generation,before.Revision,before.Latest),
            (after.State,after.Generation,after.Revision,after.Latest));
        await Close((runtime,center));
        Assert.Equal(content,File.Exists(legacy) ? File.ReadAllText(legacy) : null);
    }

    // The private half of the profile's key, for the scenarios in which Longe itself packs.
    private void KeepKey()
    {
        var file = Path.Combine(home,LocalKey.PrivateFile);
        File.WriteAllBytes(file,author.ExportPkcs8PrivateKey());
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file,UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    // A-99, S-51, R-48.
    [Fact]
    public async Task A99_TakesAnApplicationApartAndPutsAChangedOneBack()
    {
        KeepKey();
        var (runtime,center) = await Open();
        const string page = "<!doctype html><html><body>待办 é &amp;</body></html>";
        // What the author declared and the desk does not offer to change.
        var given = System.Text.Json.JsonSerializer.Serialize(new ProvidedInterface[] { Opens() },DevelopmentProfile.Json);
        var made = Raw(Manifest("todo",",\"provides\":" + given,version:"1.0.9"),"todo.html",html:page);
        var choice = Choose(center,made);
        await center.ApplyAsync(choice);
        var opened = await center.OpenAsync(choice.Key);
        await center.CallAsync(new AppCall(opened.Key,opened.Generation,opened.Token,"data.write",new DraftEdit("不外传的内容",0,opened.Generation)));

        var source = center.Source(choice.Key);
        Assert.Equal((page,"todo.html","1.0.9","todo",true),(source.Text,source.Entry,source.Version,source.Name,source.Own));
        Assert.Equal(made.Manifest,source.Manifest);
        Assert.DoesNotContain("不外传的内容",source.Text + source.Manifest);

        var before = App(center,choice.Key).Installation;
        var changed = page.Replace("待办","我的待办");
        var packed = await center.RewriteAsync(choice.Key,new(changed," 我的待办 ",source.Version,source.Digest));
        Assert.Equal(("upgrade","1.0.10","我的待办"),(packed.Preview.Action,packed.Preview.Application.Version,packed.Preview.Application.Name));
        Assert.Equal(choice.Key,packed.Preview.Key);
        // Only looking and packing leave the version in use as it was.
        var still = App(center,choice.Key).Installation;
        Assert.Equal((before.State,before.Generation,before.Version,before.Revision,before.ReceiptCount),
            (still.State,still.Generation,still.Version,still.Revision,still.ReceiptCount));
        var expected = JsonNode.Parse(source.Manifest)!.AsObject();
        expected["version"] = "1.0.10";
        expected["name"] = "我的待办";
        Assert.True(JsonNode.DeepEquals(expected,JsonNode.Parse(packed.Package.Manifest)));

        await center.ApplyAsync(Choose(center,packed.Package));
        var after = App(center,choice.Key).Installation;
        Assert.Equal(("active",before.Generation + 1,"1.0.10"),(after.State,after.Generation,after.Version));
        Assert.Equal(changed,center.Source(choice.Key).Text);
        Assert.Equal("不外传的内容",center.Export(choice.Key).Text);
        // The window was still showing the version before.
        Assert.Equal("STALE",(await Assert.ThrowsAsync<HostError>(() =>
            center.RewriteAsync(choice.Key,new(page,"todo",source.Version,source.Digest)))).Code);
        await Close((runtime,center));
    }

    // A-99, R-22, R-48. Two windows can be editing different copies of the same version.
    [Fact]
    public async Task A99_ReplacingTheSameVersionInvalidatesAnOpenEditor()
    {
        KeepKey();
        var (runtime,center) = await Open();
        var key = await Install(center,Make("todo"));
        var original = center.Source(key);
        const string revised = "<!doctype html><html><body>另一个窗口</body></html>";
        var replacement = Choose(center,Make("todo",html:revised));
        Assert.Equal("applied",(await center.ApplyAsync(replacement)).Phase);
        var current = center.Source(key);
        Assert.Equal(original.Version,current.Version);
        Assert.NotEqual(original.Digest,current.Digest);
        var before = App(center,key).Installation;
        Assert.Equal("STALE",(await Assert.ThrowsAsync<HostError>(() =>
            center.RewriteAsync(key,new(original.Text,"我的待办",original.Version,original.Digest)))).Code);
        Assert.Equal("STALE",(await Assert.ThrowsAsync<HostError>(() =>
            center.RewriteAsync(key,new(current.Text,"我的待办",current.Version)))).Code);
        var after = App(center,key).Installation;
        Assert.Equal((before.Generation,before.Revision,before.Digest,before.Latest),
            (after.Generation,after.Revision,after.Digest,after.Latest));
        Assert.Equal(revised,center.Source(key).Text);
        var fresh = await center.RewriteAsync(key,new(current.Text,"我的待办",current.Version,current.Digest));
        Assert.Equal("upgrade",fresh.Preview.Action);
        await Close((runtime,center));
    }

    [Fact]
    public async Task A99_OnlyWhatWasPackedHereCanBeChanged()
    {
        KeepKey();
        using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bundled = Make("given",other:publisher);
        var provider = new ExampleProvider { Included = [new BundledPackage(publisher.ExportSubjectPublicKeyInfo(),"受信发布者",bundled)] };
        var (runtime,center) = await Open(provider);
        var given = Choose(center,bundled);
        await center.ApplyAsync(given);
        Assert.False(center.Source(given.Key).Own);
        Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(() => center.RewriteAsync(given.Key,new("<p>x</p>","x","1.0.0")))).Code);

        var own = Choose(center,Make("own"));
        await center.ApplyAsync(own);
        foreach (var bad in new AppRewrite[] { new("","x","1.0.0"), new("   ","x","1.0.0"), new("<p>x</p>","","1.0.0"),
            new("<p>x</p>","   ","1.0.0"), new("<p>x</p>",new string('字',49),"1.0.0"),
            new(new string('a',400_001),"x","1.0.0"), new("<p>x</p>","x",null!) })
            Assert.Equal("BAD_INPUT",(await Assert.ThrowsAsync<HostError>(() => center.RewriteAsync(own.Key,bad))).Code);
        // Disabled app can still be inspected, but Source reports Active == false and Rewrite refuses with DISABLED.
        await center.ApplyAsync(Request(center,own.Key,"disable"));
        Assert.False(center.Source(own.Key).Active);
        Assert.Equal("DISABLED",(await Assert.ThrowsAsync<HostError>(() => center.RewriteAsync(own.Key,new("<p>x</p>","x","1.0.0")))).Code);
        await center.ApplyAsync(Request(center,own.Key,"enable"));
        Assert.True(center.Source(own.Key).Active);
        // R-48, R-49. Both operations produce previews. Neither applies the proposed change.
        Assert.Equal("upgrade",(await center.RewriteAsync(own.Key,new("<p>x</p>","x","1.0.0",center.Source(own.Key).Digest))).Preview.Action);
        Assert.Equal("install",(await center.PackAsync(new PackRequest(Path.Combine(Shelf,"notes")))).Preview.Action);
        Assert.Equal("1.0.0",center.Source(own.Key).Version);
        Assert.Equal(2,center.State().Applications.Length);
        await Close((runtime,center));
    }

    // R-27, R-48, R-49. Under STORAGE_PAUSED, RewriteAsync and shelf PackAsync fail closed with zero disk writes.
    [Fact]
    public async Task R27_DeskPackingAndRewriteRefuseWhenStoragePaused()
    {
        KeepKey();
        await using var health = new StorageHealth(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home,runtime,null,health);
        await center.StartAsync();
        var own = Choose(center,Make("own"));
        await center.ApplyAsync(own);
        Assert.True(health.Report(new IOException("No space left on device",28),"applications"));
        Assert.Equal("STORAGE_PAUSED",(await Assert.ThrowsAsync<HostError>(() =>
            center.RewriteAsync(own.Key,new("<p>new</p>","own","1.0.0")))).Code);
        Assert.Equal("STORAGE_PAUSED",(await Assert.ThrowsAsync<HostError>(() =>
            center.PackAsync(new PackRequest(Path.Combine(Shelf,"notes"))))).Code);
    }

    // A-98, R-49, workbench T-106. Every source that comes with Longe passes the same admission as anyone's folder.
    [Fact]
    public async Task A98_WhatComesWithLongePacksAndInstallsLikeAnyOther()
    {
        File.Delete(Path.Combine(home,VerifiedPackage.TrustFile));
        var (runtime,center) = await Open();
        var folders = Directory.GetDirectories(Shelf);
        Assert.Equal(["claude","codex","notes","pi","tasks"],folders.Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
        foreach (var folder in folders)
        {
            var packed = await center.PackAsync(new PackRequest(folder));
            Assert.Equal(("install",Signer.Local),(packed.Preview.Action,packed.Preview.Signer));
            Assert.Empty(packed.Preview.Dependencies ?? []);
            // Packing installs nothing.
            Assert.DoesNotContain(center.State().Applications,a => a.Key == packed.Preview.Key);
            await center.ApplyAsync(Choose(center,packed.Package));
            Assert.True(center.Source(packed.Preview.Key).Own);
        }
        var ids = center.State().Applications.Select(a => a.Id).ToHashSet();
        Assert.All(LocalAgents.All,kind => Assert.Contains(kind.Package,ids));
        await Close((runtime,center));
    }

    // Workbench R-50, R-53. Which shells are running, however they stopped: disabled or uninstalled.
    [Fact]
    public async Task R50_RunningPackagesFollowEveryChange()
    {
        var (runtime,center) = await Open();
        Assert.Empty(center.RunningPackages());
        var one = Choose(center,Make("one"));
        await center.ApplyAsync(one);
        var two = Choose(center,Make("two"));
        await center.ApplyAsync(two);
        Assert.Equal(["test.one","test.two"],center.RunningPackages().Order(StringComparer.Ordinal));
        await center.ApplyAsync(Request(center,one.Key,"disable"));
        Assert.Equal(["test.two"],center.RunningPackages());
        await center.ApplyAsync(Request(center,one.Key,"enable"));
        Assert.Equal(2,center.RunningPackages().Length);
        await center.ApplyAsync(Request(center,one.Key,"uninstall"));
        Assert.Equal(["test.two"],center.RunningPackages());
        await center.ApplyAsync(Request(center,two.Key,"disable"));
        Assert.Empty(center.RunningPackages());
        await Close((runtime,center));
    }

    // R-46, R-50, workbench R-53. Only listed values are kept, and an old profile without them reads as the defaults.
    [Fact]
    public void A97_DeskChoicesAreChecked()
    {
        var settings = new ShellSettings(home);
        var first = settings.Read();
        Assert.Equal(("shore",true,true,"longe"),(first.DeskStyle,first.DeskOpen,first.DeskHints,first.Steward));
        foreach (var patch in new ShellPreferencesPatch[] { new(0,DeskStyle:"lacquer"), new(0,DeskStyle:""), new(0,Steward:"liupei"), new(0,Steward:"someone") })
            Assert.Equal("BAD_INPUT",Refused(() => settings.Apply(patch)).Code);
        // R-53. Changing who keeps the desk requires explicit confirmation.
        Assert.Equal("DENIED",Refused(() => settings.Apply(new(0,Steward:"codex"))).Code);
        Assert.Equal(first,settings.Read());
        var saved = settings.Apply(new(0,DeskStyle:"glaze",DeskOpen:false,DeskHints:false,Steward:"codex",StewardConfirmed:true));
        Assert.Equal(("glaze",false,false,"codex"),(saved.DeskStyle,saved.DeskOpen,saved.DeskHints,saved.Steward));
        Assert.Equal(saved,new ShellSettings(home).Read());
        // Bulk Save cannot silently change Steward either.
        var bulk = settings.Save(saved with { DeskOpen = true, Steward = "claude" });
        Assert.Equal("codex",bulk.Steward);
        saved = bulk;
        Assert.Equal("STALE",Refused(() => settings.Apply(new(0,DeskStyle:"shore"))).Code);
        // R-50. Turned down once, remembered across restarts, sixty at most, and never as words.
        var revision = saved.Revision;
        foreach (var bad in new[] { "写周报","","ABCDEF01234567","0123456789abcde" })
            Assert.Equal("BAD_INPUT",Refused(() => settings.Apply(new(revision,DeskPass:bad))).Code);
        for (var i = 0; i < 62; i++) revision = settings.Apply(new(revision,DeskPass:i.ToString("x14"))).Revision;
        Assert.Equal(revision,settings.Apply(new(revision,DeskPass:61.ToString("x14"))).Revision);
        Assert.Equal(Enumerable.Range(2,60).Select(i => i.ToString("x14")),new ShellSettings(home).Read().DeskPassed!);
        File.WriteAllText(Path.Combine(home,"shell-preferences-v1.json"),"""{"showTutorial":false,"revision":4}""");
        Assert.Equal(("shore","longe",4L),(settings.Read().DeskStyle,settings.Read().Steward,settings.Read().Revision));
        // D-123. A profile that kept one of the five earlier styles still opens, with the default and everything else as it was.
        foreach (var old in new[] { "lacquer","water","scroll","stone","bamboo" })
        {
            File.WriteAllText(Path.Combine(home,"shell-preferences-v1.json"),$$"""{"showTutorial":false,"revision":4,"deskStyle":"{{old}}","deskOpen":false}""");
            Assert.Equal(("shore",false,4L),(settings.Read().DeskStyle,settings.Read().DeskOpen,settings.Read().Revision));
        }
        Assert.Equal("glaze",settings.Apply(new(4,DeskStyle:"glaze")).DeskStyle);
        File.WriteAllText(Path.Combine(home,"shell-preferences-v1.json"),"""{"showTutorial":false,"revision":4,"deskStyle":"neon"}""");
        Assert.Equal("READ_ONLY",Refused(() => settings.Read()).Code);
    }

    // D-108 (#273, #274). Degeneration guard thresholds can only be raised (>= defaults, never disabled);
    // stream watchdog timeouts stay safely bounded and old profiles default cleanly.
    [Fact]
    public void D108_AdvancedGuardAndWatchdogPreferencesAreBoundedAndNonDisableable()
    {
        var settings = new ShellSettings(home);
        var initial = settings.Read();
        Assert.Equal((20,4000,16384,60,60),
            (initial.RepeatedCallThreshold,initial.ReasoningLoopMinSpan,initial.RunawayArgsWindow,
             initial.StreamIdleTimeoutSeconds,initial.StreamAbsoluteTimeoutMinutes));

        // Lowering degeneration thresholds below defaults or disabling via 0/-1 is rejected.
        foreach (var bad in new ShellPreferencesPatch[]
        {
            new(0,RepeatedCallThreshold:0),
            new(0,RepeatedCallThreshold:19),
            new(0,RepeatedCallThreshold:201),
            new(0,ReasoningLoopMinSpan:0),
            new(0,ReasoningLoopMinSpan:3999),
            new(0,RunawayArgsWindow:0),
            new(0,RunawayArgsWindow:16383),
            new(0,StreamIdleTimeoutSeconds:14),
            new(0,StreamIdleTimeoutSeconds:601),
            new(0,StreamAbsoluteTimeoutMinutes:14),
            new(0,StreamAbsoluteTimeoutMinutes:241)
        })
            Assert.Equal("BAD_INPUT",Refused(() => settings.Apply(bad)).Code);

        // Raising within valid bounds persists cleanly across restarts.
        var raised = settings.Apply(new(0,
            RepeatedCallThreshold:35,
            ReasoningLoopMinSpan:8000,
            RunawayArgsWindow:32768,
            StreamIdleTimeoutSeconds:90,
            StreamAbsoluteTimeoutMinutes:120));
        var reloaded = new ShellSettings(home).Read();
        Assert.Equal((35,8000,32768,90,120),
            (reloaded.RepeatedCallThreshold,reloaded.ReasoningLoopMinSpan,reloaded.RunawayArgsWindow,
             reloaded.StreamIdleTimeoutSeconds,reloaded.StreamAbsoluteTimeoutMinutes));
        Assert.Equal(raised.ToGuardSettings(),reloaded.ToGuardSettings());

        // Legacy profile without the five new fields reads with safe defaults.
        File.WriteAllText(Path.Combine(home,"shell-preferences-v1.json"),"""{"showTutorial":false,"revision":7}""");
        var legacy = new ShellSettings(home).Read();
        Assert.Equal((20,4000,16384,60,60),
            (legacy.RepeatedCallThreshold,legacy.ReasoningLoopMinSpan,legacy.RunawayArgsWindow,
             legacy.StreamIdleTimeoutSeconds,legacy.StreamAbsoluteTimeoutMinutes));
    }
}
