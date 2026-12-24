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
    private string ModeFile => Path.Combine(home,DeveloperModeRecord.File);

    // A-49, A-101, R-47. On for a profile that never chose, and only looking leaves no record.
    [Fact]
    public async Task A101_AProfileThatNeverChoseStartsOpenWithoutTouchingAnyApplication()
    {
        var (runtime,center) = await Open();
        var diary = Choose(center,Make("diary"));
        await center.ApplyAsync(diary);
        await center.ApplyAsync(Request(center,diary.Key,"disable"));
        var before = App(center,diary.Key).Installation;
        await Close((runtime,center));
        File.Delete(ModeFile);
        for (var start = 0; start < 2; start++)
        {
            (runtime,center) = await Open();
            Assert.True(center.DeveloperState().Enabled);
            var after = App(center,diary.Key).Installation;
            Assert.Equal(("disabled",before.Generation,before.Revision,before.ReceiptCount),
                (after.State,after.Generation,after.Revision,after.ReceiptCount));
            await Close((runtime,center));
            Assert.False(File.Exists(ModeFile));
        }
    }

    // R-47. Whatever is there but cannot be read is closed. It never becomes the default.
    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{"enabled":true}""")]
    [InlineData("""{"enabled":true,"closing":["not-a-key"]}""")]
    public async Task A49_ADamagedChoiceIsClosed(string content)
    {
        File.WriteAllText(ModeFile,content);
        var (runtime,center) = await Open();
        Assert.False(center.DeveloperState().Enabled);
        Assert.Equal("BAD_SIGNATURE",Refused(() => center.Inspect(Make("diary"))).Code);
        await Close((runtime,center));
    }

    [Fact]
    public void A49_ALinkOrAFolderInItsPlaceIsClosed()
    {
        File.Delete(ModeFile);
        File.CreateSymbolicLink(ModeFile,Path.Combine(home,"nowhere"));
        Assert.False(DeveloperModeRecord.Read(home).On);
        File.Delete(ModeFile);
        Directory.CreateDirectory(ModeFile);
        Assert.False(DeveloperModeRecord.Read(home).On);
        Directory.Delete(ModeFile);
        Assert.True(DeveloperModeRecord.Read(home).On);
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
        var packed = await center.RewriteAsync(choice.Key,new(changed," 我的待办 ",source.Version));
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
            center.RewriteAsync(choice.Key,new(page,"todo",source.Version)))).Code);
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
        foreach (var bad in new AppRewrite[] { new("","x","1.0.0"), new("<p>x</p>","","1.0.0"), new("<p>x</p>",new string('字',49),"1.0.0"),
            new(new string('a',400_001),"x","1.0.0"), new("<p>x</p>","x",null!) })
            Assert.Equal("BAD_INPUT",(await Assert.ThrowsAsync<HostError>(() => center.RewriteAsync(own.Key,bad))).Code);
        // R-48, R-49. With the mode closed one can still look, but nothing is packed.
        await center.SwitchDeveloperModeAsync(new DeveloperSwitch(false,true));
        Assert.Equal("own.html",center.Source(own.Key).Entry);
        Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(() => center.RewriteAsync(own.Key,new("<p>x</p>","x","1.0.0")))).Code);
        Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(() => center.PackAsync(new PackRequest(Path.Combine(Shelf,"notes"))))).Code);
        await Close((runtime,center));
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

    // Workbench R-50, R-53. Which shells are running, however they stopped: disabled, uninstalled or closed with the mode.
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
        await center.SwitchDeveloperModeAsync(new DeveloperSwitch(false,true));
        Assert.Empty(center.RunningPackages());
        await Close((runtime,center));
    }

    // R-46, R-50, workbench R-53. Only listed values are kept, and an old profile without them reads as the defaults.
    [Fact]
    public void A97_DeskChoicesAreChecked()
    {
        var settings = new ShellSettings(home);
        var first = settings.Read();
        Assert.Equal(("lacquer",true,true,"longe"),(first.DeskStyle,first.DeskOpen,first.DeskHints,first.Steward));
        foreach (var patch in new ShellPreferencesPatch[] { new(0,DeskStyle:"wood"), new(0,DeskStyle:""), new(0,Steward:"liupei"), new(0,Steward:"someone") })
            Assert.Equal("BAD_INPUT",Refused(() => settings.Apply(patch)).Code);
        Assert.Equal(first,settings.Read());
        var saved = settings.Apply(new(0,DeskStyle:"scroll",DeskOpen:false,DeskHints:false,Steward:"codex"));
        Assert.Equal(("scroll",false,false,"codex"),(saved.DeskStyle,saved.DeskOpen,saved.DeskHints,saved.Steward));
        Assert.Equal(saved,new ShellSettings(home).Read());
        Assert.Equal("STALE",Refused(() => settings.Apply(new(0,DeskStyle:"lacquer"))).Code);
        // R-50. Turned down once, remembered across restarts, sixty at most, and never as words.
        var revision = saved.Revision;
        foreach (var bad in new[] { "写周报","","ABCDEF01234567","0123456789abcde" })
            Assert.Equal("BAD_INPUT",Refused(() => settings.Apply(new(revision,DeskPass:bad))).Code);
        for (var i = 0; i < 62; i++) revision = settings.Apply(new(revision,DeskPass:i.ToString("x14"))).Revision;
        Assert.Equal(revision,settings.Apply(new(revision,DeskPass:61.ToString("x14"))).Revision);
        Assert.Equal(Enumerable.Range(2,60).Select(i => i.ToString("x14")),new ShellSettings(home).Read().DeskPassed!);
        File.WriteAllText(Path.Combine(home,"shell-preferences-v1.json"),"""{"showTutorial":false,"revision":4}""");
        Assert.Equal(("lacquer","longe",4L),(settings.Read().DeskStyle,settings.Read().Steward,settings.Read().Revision));
    }
}
