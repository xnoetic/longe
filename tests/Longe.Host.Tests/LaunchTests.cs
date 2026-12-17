using System.Security.Cryptography;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

public sealed partial class CenterScenarios
{
    // D-27. The designated home package is a launch choice, never a GET side effect.
    [Theory]
    [InlineData("disable")]
    [InlineData("uninstall")]
    public async Task D27_OnlyFreshCanPrepareAndOnlyLiveCanOpen(string action)
    {
        var services=new BuiltinServices(home);
        var bundle=Assert.Single(services.Included).Bundle;
        await using var runtime=new HostRuntime();
        await runtime.StartAsync();
        await using var center=new ApplicationCenter(home,runtime,services);
        await center.StartAsync();
        var plan=center.State().Home;
        Assert.Equal("prepare",plan.Action);
        Assert.Empty(center.State().Applications);
        var first=Choose(center,bundle);
        var stale=Choose(center,bundle);
        Assert.Equal(first.Key,plan.Key);
        Assert.Equal("applied",(await center.ApplyAsync(first)).Phase);
        Assert.Equal("open",center.State().Home.Action);
        await center.ApplyAsync(Request(center,first.Key,action));
        Assert.Equal("management",center.State().Home.Action);
        await Assert.ThrowsAsync<HostError>(()=>center.ApplyAsync(stale));
        Assert.Equal("management",center.State().Home.Action);
        Assert.Equal(2,Assert.Single(center.State().Applications).Installation.ReceiptCount);
    }

    [Fact]
    public async Task D27_DamagedIdentityDoesNotCountAsNew()
    {
        var services=new BuiltinServices(home);
        await using var runtime=new HostRuntime();
        await runtime.StartAsync();
        await using var center=new ApplicationCenter(home,runtime,services);
        var key=center.Inspect(Assert.Single(services.Included).Bundle).Key;
        Directory.CreateDirectory(Path.Combine(home,"applications",key));
        await center.StartAsync();
        Assert.Equal("PARTIAL",center.State().Diagnostic);
        Assert.Equal("management",center.State().Home.Action);
    }

    private sealed class NextEdition(BuiltinServices current,string oldPublisher) : IApplicationServices
    {
        public IReadOnlyList<BundledPackage> Included=>current.Included;
        public bool Retired(string identity)=>identity==oldPublisher;
        public IScopedServices Bind(ServiceBinding binding)=>current.Bind(binding);
        public string? Export(AppOwner owner)=>current.Export(owner);
    }

    // D-27. Rotation for S-21 must preserve export and explicit stops from #56.
    [Fact]
    public void D27_PreviousMainIsRetiredButTheCurrentWorkbenchIsLive()
    {
        var services=new BuiltinServices(home);
        Assert.True(services.Retired("ai.longe.workbench@0070d912bbcfceec1e7be4ce4857496a6234bae68e55e018e44a5a72f9d49943"));
        Assert.True(services.Retired("ai.longe.workbench@71476cd2d0f31774585355cd934381a4d311cf88210371be2158ced6f4d959dd"));
        Assert.True(services.Retired("ai.longe.workbench@6c0fdf1cbb14ced1cf6d08f1729bc05d22a84e1bdc6a0ac53f5987719d6d14b5"));
        Assert.True(services.Retired("ai.longe.workbench@02407bffe7fd17f39777d04e76ccc0c797cd882df5d77a652a9cc791ebf58102"));
        var current=Assert.Single(services.Included);
        Assert.True(services.Retired("ai.longe.workbench@5abaa60304f77f7fec6619ec89b0fe7969c11f44158ccb8b63dddd15c1c2da57"));
        Assert.True(services.Retired("ai.longe.workbench@38a3b94713df6714d686e580c5510d60d8d9d4dc3239fb5ebefc851a1a078926"));
        Assert.True(services.Retired("ai.longe.workbench@07eca7b6a0da8f33a5aef35d182a8813198f6a4d06862c67e56a0c57cf1950cc"));
        Assert.True(services.Retired("ai.longe.workbench@fb2c38aa273190ef759499d7b12f211759348173038884dbb3b2ef8b76a03441"));
        Assert.True(services.Retired("ai.longe.workbench@271c5438b8b7bf383097bd95a32621db7c9f148734660c6cc3215a3fbdb1249f"));
        Assert.True(services.Retired("ai.longe.workbench@7b6cb0979eeede805c64ad232baf29d01e8d99e90d995589ae0d7d5409bb7a3b"));
        Assert.True(services.Retired("ai.longe.workbench@4be83d6e75e549f8d2a4afaee01b95378fbdc3c84b74ed2589da18a971581f8a"));
        Assert.True(services.Retired("ai.longe.workbench@a9d4e292f2288f049e0ef9cd96ee0595aca922fa63ab1c4fc97349dfbe525f0a"));
        Assert.True(services.Retired("ai.longe.workbench@7408d5f8c00f1b7be0330410d6c5de5f4cf2cee5aa791ba60e8fd1f01e7d72f7"));
        Assert.True(services.Retired("ai.longe.workbench@98e17064a927a1b38a42ca16a45f5b70ad3148ed91f9ba65040bad36611f636e"));
        Assert.True(services.Retired("ai.longe.workbench@7d59012a646ae7503145d56740df19b5ddb6f73631dec04d94df15250bfd642b"));
        Assert.True(services.Retired("ai.longe.workbench@422eb39279576fec803afe06c05bff7462769995390503baeea3e23dd5b9574f"));
        Assert.True(services.Retired("ai.longe.workbench@3552b3f6c0a82e107f741f4c73de64ac7fae4220d5f0273e6c71b467e822869d"));
        Assert.True(services.Retired("ai.longe.workbench@af1f96dec8a9010237ecdcaccbf10fa4a38efa90dbac6cde5b82950f0897795f"));
        Assert.True(services.Retired("ai.longe.workbench@c808e2ba09c2c154482a771991c70cdc0702362c953b6bf488b086682031e5f3"));
        Assert.True(services.Retired("ai.longe.workbench@e5de1682d0c8b812999250c5421dc5888318077ea02a6d47ab87b622d16c70a3"));
        Assert.True(services.Retired("ai.longe.workbench@14e861fc6dffca384da86dec3b0903b81a3a7b6529e12100d40ac6a1b5d1d7da"));
        Assert.True(services.Retired("ai.longe.workbench@4fade3a267c82673a4e1f3caf423d6929b62db2479a9e0fa0755fd6fdc7a8b4c"));
        Assert.False(services.Retired(VerifiedPackage.Inspect(current.Bundle,current.PublicKey).Owner));
    }

    [Fact]
    public void S21_CatalogueSignatureBindsTheExactPackage()
    {
        var key=author.ExportSubjectPublicKeyInfo();
        var first=VerifiedPackage.Inspect(Make("first"),key);
        var second=VerifiedPackage.Inspect(Make("second"),key);
        var signed=author.SignData(AgentDesk.BundledSkillDescriptor(first.Digest),HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        // Use the same strict JSON settings as the Host, including a profile without this field.
        var profile=JsonSerializer.SerializeToNode(new {publicKey=key,bundle=first.Bundle,editor="",
            editorSignature=Array.Empty<byte>()},DevelopmentProfile.Json)!.AsObject();
        BuiltinServices.Distribution Read()=>profile.Deserialize<BuiltinServices.Distribution>(DevelopmentProfile.Json)!;
        Assert.False(Read().VerifySkills(first,author));
        profile["skillsSignature"]=null;
        Assert.False(Read().VerifySkills(first,author));
        profile["skillsSignature"]="not-base64";
        Assert.False(Read().VerifySkills(first,author));
        profile["skillsSignature"]=Convert.ToBase64String(signed);
        Assert.True(Read().VerifySkills(first,author));
        Assert.False(Read().VerifySkills(second,author));
        signed[0]^=1;
        profile["skillsSignature"]=Convert.ToBase64String(signed);
        Assert.False(Read().VerifySkills(first,author));
    }

    // R-13. An unrelated signed application with agent@1 can chat but has no workbench catalogue.
    [Fact]
    public async Task S21_OtherApplicationDoesNotInheritTheWorkbenchSkills()
    {
        var services=new BuiltinServices(home);
        await using var runtime=new HostRuntime();
        await runtime.StartAsync();
        await using var center=new ApplicationCenter(home,runtime,services);
        await center.StartAsync();
        var selected=Choose(center,Make("other",scopes:["sessions@1","agent@1"],api:2,data:2));
        await center.ApplyAsync(selected);
        var page=await center.OpenAsync(selected.Key);
        var list=(JsonElement)await center.InvokeAsync(Message(page,"skills"));
        Assert.Empty(list.GetProperty("skills").EnumerateArray());
        var sessions=(JsonElement)await center.InvokeAsync(Message(page));
        Assert.Empty(sessions.GetProperty("sessions").EnumerateArray());
    }

    // A retired development signer can leave an archive but never a runnable page.
    // First launch in the new edition must also respect an earlier deliberate stop.
    [Theory]
    [InlineData(null,"prepare")]
    [InlineData("disable","management")]
    [InlineData("uninstall","management")]
    public async Task D27_RetiredIdentityCanOnlyExportItsOwnHistory(string? action,string expected)
    {
        var services=new BuiltinServices(home);
        var package=Make("previous",scopes:["sessions@1"],api:2,data:2);
        var identity=VerifiedPackage.Inspect(package,author.ExportSubjectPublicKeyInfo()).Owner;
        var session=Guid.NewGuid().ToString("N");
        const string text="prior-edition-draft";
        string? archive;
        OpenedApplication prior;
        await using (var runtime=new HostRuntime())
        {
            await runtime.StartAsync();
            await using var center=new ApplicationCenter(home,runtime,services);
            await center.StartAsync();
            var selected=Choose(center,package);
            await center.ApplyAsync(selected);
            prior=await center.OpenAsync(selected.Key);
            await center.InvokeAsync(Message(prior,"create") with {Input=JsonSerializer.SerializeToElement(new {session})});
            await center.InvokeAsync(Message(prior,"draft") with {Input=JsonSerializer.SerializeToElement(new {session,text,version=0})});
            archive=await center.ExportSessionsAsync(prior.Key);
            Assert.Contains(text,archive);
            if (action!=null) await center.ApplyAsync(Request(center,selected.Key,action));
        }
        await using var engine=new HostRuntime();
        await engine.StartAsync();
        await using var next=new ApplicationCenter(home,engine,new NextEdition(services,identity));
        await next.StartAsync();
        var state=next.State();
        Assert.Equal(expected,state.Home.Action);
        Assert.Empty(state.Applications);
        Assert.Equal(prior.Key,Assert.Single(state.Histories).Key);
        Assert.Equal(archive,await next.ExportSessionsAsync(prior.Key));
        await Assert.ThrowsAsync<HostError>(()=>next.OpenAsync(prior.Key));
        await Assert.ThrowsAsync<HostError>(()=>next.InvokeAsync(Message(prior)));
        var fresh=Choose(next,Assert.Single(services.Included).Bundle);
        Assert.NotEqual(prior.Key,fresh.Key);
        await next.ApplyAsync(fresh);
        var page=await next.OpenAsync(fresh.Key);
        var list=(JsonElement)await next.InvokeAsync(Message(page));
        Assert.Empty(list.GetProperty("sessions").EnumerateArray());
        Assert.Equal(archive,await next.ExportSessionsAsync(prior.Key));
    }

    // D-41. Real partitions and bindings. Only the workbench in this Host's own catalogue takes the settings
    // along. Sessions stay behind, and an application installed from a file sees neither.
    [Fact]
    public async Task D41_OnlyTheBundledWorkbenchKeepsProviderSettingsAcrossSigners()
    {
        var services=new BuiltinServices(home);
        string[] scopes=["sessions@1","agent@1","models@1"];
        var package=Make("previous",scopes:scopes,api:2,data:2);
        var identity=VerifiedPackage.Inspect(package,author.ExportSubjectPublicKeyInfo()).Owner;
        var session=Guid.NewGuid().ToString("N");
        ServiceRequest Owner(OpenedApplication page,string operation,object input)=>
            Message(page,operation) with {Input=JsonSerializer.SerializeToElement(input)};
        async Task<string[]> Routes(ApplicationCenter center,OpenedApplication page)=>
            [..((JsonElement)await center.DecideAsync(Owner(page,"providers",new {}))).GetProperty("providers")
                .EnumerateArray().Select(p=>p.GetProperty("route").GetString()!)];
        await using (var runtime=new HostRuntime())
        {
            await runtime.StartAsync();
            await using var center=new ApplicationCenter(home,runtime,services);
            await center.StartAsync();
            var selected=Choose(center,package);
            await center.ApplyAsync(selected);
            var prior=await center.OpenAsync(selected.Key);
            await center.InvokeAsync(Owner(prior,"create",new {session}));
            await center.DecideAsync(Owner(prior,"provider",new {action="save",route="deepseek",profile=new {}}));
            Assert.Equal(["deepseek"],await Routes(center,prior));
        }
        await using var engine=new HostRuntime();
        await engine.StartAsync();
        await using var next=new ApplicationCenter(home,engine,new NextEdition(services,identity));
        await next.StartAsync();
        var bundled=Choose(next,Assert.Single(services.Included).Bundle);
        await next.ApplyAsync(bundled);
        var page=await next.OpenAsync(bundled.Key);
        Assert.Equal(["deepseek"],await Routes(next,page));
        var list=(JsonElement)await next.InvokeAsync(Message(page));
        Assert.Empty(list.GetProperty("sessions").EnumerateArray());
        var chosen=Choose(next,Make("other",scopes:scopes,api:2,data:2));
        await next.ApplyAsync(chosen);
        Assert.Empty(await Routes(next,await next.OpenAsync(chosen.Key)));
    }

    [Fact]
    public void D27_TutorialChoiceSurvivesRestartAndRejectsStaleTabs()
    {
        var ui=new ShellSettings(home);
        var initial=ui.Read();
        Assert.False(initial.ShowTutorial);
        var saved=ui.Save(initial with {ShowTutorial=true});
        Assert.True(new ShellSettings(home).Read().ShowTutorial);
        Assert.Equal("STALE",Assert.Throws<HostError>(()=>ui.Save(initial)).Code);
        Assert.Equal(saved,ui.Read());
        Assert.False(ui.Save(saved with {ShowTutorial=false}).ShowTutorial);
    }

    [Fact]
    public void D59_ExtendedShellPreferencesPatchValidateAndLoadLegacyProfiles()
    {
        // Legacy profile containing only ShowTutorial + Revision loads cleanly with D-59 defaults.
        File.WriteAllText(Path.Combine(home,"shell-preferences-v1.json"),"{\"showTutorial\":true,\"revision\":3}\n");
        var ui=new ShellSettings(home);
        var loaded=ui.Read();
        Assert.Equal((true,3L,"light",true,true,"standard","enter",13),
            (loaded.ShowTutorial,loaded.Revision,loaded.ThemeMode,loaded.ShowLandscape,loaded.ShowSolarTermName,loaded.ChatWidth,loaded.SendShortcut,loaded.TerminalFontSize));

        // Partial patches preserve untouched fields and bump revision.
        var themed=ui.Apply(new ShellPreferencesPatch(loaded.Revision,ThemeMode:"system",ChatWidth:"wide",SendShortcut:"mod-enter",TerminalFontSize:15));
        Assert.Equal((true,4L,"system",true,true,"wide","mod-enter",15),
            (themed.ShowTutorial,themed.Revision,themed.ThemeMode,themed.ShowLandscape,themed.ShowSolarTermName,themed.ChatWidth,themed.SendShortcut,themed.TerminalFontSize));

        var noLandscape=ui.Apply(new ShellPreferencesPatch(themed.Revision,ShowLandscape:false,ShowSolarTermName:false));
        Assert.Equal((5L,"system",false,false,"wide","mod-enter",15),
            (noLandscape.Revision,noLandscape.ThemeMode,noLandscape.ShowLandscape,noLandscape.ShowSolarTermName,noLandscape.ChatWidth,noLandscape.SendShortcut,noLandscape.TerminalFontSize));
        Assert.Equal(noLandscape,new ShellSettings(home).Read());

        // Stale revision and invalid field values are rejected without mutating saved state.
        Assert.Equal("STALE",Assert.Throws<HostError>(()=>ui.Apply(new ShellPreferencesPatch(themed.Revision,ThemeMode:"dark"))).Code);
        foreach (var bad in new[]
        {
            new ShellPreferencesPatch(noLandscape.Revision,ThemeMode:"sepia"),
            new ShellPreferencesPatch(noLandscape.Revision,ChatWidth:"ultra"),
            new ShellPreferencesPatch(noLandscape.Revision,SendShortcut:"ctrl"),
            new ShellPreferencesPatch(noLandscape.Revision,TerminalFontSize:9),
            new ShellPreferencesPatch(noLandscape.Revision,TerminalFontSize:24)
        })
            Assert.Equal("BAD_INPUT",Assert.Throws<HostError>(()=>ui.Apply(bad)).Code);
        Assert.Equal(noLandscape,ui.Read());
    }

    [Fact]
    public void D33_HandMadeOrderSurvivesRestartWithoutNamesAndRejectsStaleTabs()
    {
        var rail=new RailSettings(home);
        var initial=rail.Read();
        Assert.Equal(("project","updated","hide"),(initial.Grouping,initial.Sorting,initial.Archive));
        string first=new('a',32),second=new('b',32);
        var saved=rail.Save(initial with {Sorting="manual",Sessions=[second,first],Projects=[first]});
        Assert.Equal(saved.Revision,rail.Save(saved).Revision);
        var again=new RailSettings(home).Read();
        Assert.Equal([second,first],again.Sessions);
        Assert.Equal((saved.Revision,"manual"),(again.Revision,again.Sorting));
        Assert.Equal("STALE",Assert.Throws<HostError>(()=>rail.Save(initial)).Code);
        foreach (var bad in new[]
        {
            saved with {Sessions=["交付组的会话标题不能存在这里"]}, saved with {Sessions=[first,first]},
            saved with {Sorting="other"}, saved with {Projects=null!}
        })
            Assert.Equal("BAD_INPUT",Assert.Throws<HostError>(()=>rail.Save(bad)).Code);
        Assert.Equal(saved.Revision,rail.Read().Revision);
    }
}
