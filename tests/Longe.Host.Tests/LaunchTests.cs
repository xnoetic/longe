using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        var bundle=Assert.Single(services.Included,b=>b.Home).Bundle;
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
        var key=center.Inspect(Assert.Single(services.Included,b=>b.Home).Bundle).Key;
        Directory.CreateDirectory(Path.Combine(home,"applications",key));
        await center.StartAsync();
        Assert.Equal("PARTIAL",center.State().Diagnostic);
        Assert.Equal("management",center.State().Home.Action);
    }

    private sealed class NextEdition(BuiltinServices current,string oldPublisher) : IApplicationServices
    {
        public IReadOnlyList<BundledPackage> Included=>current.Included;
        public bool Retired(string identity)=>identity==oldPublisher || current.Retired(identity);
        public string Store(string home,string identity,string fallback)=>current.Store(home,identity,fallback);
        public IScopedServices Bind(ServiceBinding binding)=>current.Bind(binding);
        public string? Export(AppOwner owner)=>current.Export(owner);
    }

    // D-27. Rotation for S-21 must preserve export and explicit stops from #56.
    [Fact]
    public void D27_PreviousMainIsRetiredButTheCurrentWorkbenchIsLive()
    {
        var services=new BuiltinServices(home);
        // D-27. Historical Lead/Legion fixtures must still offer session export.
        Assert.True(services.Retired("ai.longe.workbench@724c92880be91c4093cb4de96d28ef16bced3c873bab59a8678113ad922460d7"));
        Assert.True(services.Retired("ai.longe.workbench@84725d76661b4eb224390f3a59c4f5993274aa1e760c4df555c2d5f092e19d16"));
        Assert.True(services.Retired("ai.longe.workbench@5eb82029533d2c7a7512d739e1faba019578385f997c7ac40aac7f42640956d5"));
        Assert.True(services.Retired("ai.longe.workbench@428c799b70ad1b973cdc81868b7a02107b5512d79a005e2a3c73dd93a17327d0"));
        Assert.True(services.Retired("ai.longe.workbench@1b0c9b7aa9340b28d951850e4701d2206559e68eeab6bee1603a2be6404b8931"));
        Assert.True(services.Retired("ai.longe.workbench@442953d16421498e55c6add456c60430cf5de0d5f3657decda33ac4d98ab958b"));
        Assert.True(services.Retired("ai.longe.workbench@70b4f876aa75377a370f54cce9e5d9dd2e4155825b3305787c98025c17451c7f"));
        Assert.True(services.Retired("ai.longe.workbench@02ef45fa1443017016a23dd0056c2a8c924182fb6a81e40fd71a0601b0e58ae5"));
        Assert.True(services.Retired("ai.longe.workbench@936139f6e68103ea9262a07fc329f39f3035d73b7a988d8066eec9e62c73e325"));
        Assert.True(services.Retired("ai.longe.workbench@579ccb2a8e55d63de55ccea69f594f56f1309331f9cca2d4bbf5e3c31d12aeed"));
        Assert.True(services.Retired("ai.longe.workbench@0070d912bbcfceec1e7be4ce4857496a6234bae68e55e018e44a5a72f9d49943"));
        Assert.True(services.Retired("ai.longe.workbench@71476cd2d0f31774585355cd934381a4d311cf88210371be2158ced6f4d959dd"));
        Assert.True(services.Retired("ai.longe.workbench@6c0fdf1cbb14ced1cf6d08f1729bc05d22a84e1bdc6a0ac53f5987719d6d14b5"));
        Assert.True(services.Retired("ai.longe.workbench@02407bffe7fd17f39777d04e76ccc0c797cd882df5d77a652a9cc791ebf58102"));
        var current=Assert.Single(services.Included,b=>b.Home);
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
        var strict = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
            PropertyNameCaseInsensitive = false,
            RespectRequiredConstructorParameters = true,
            AllowDuplicateProperties = false,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        };
        var profile=JsonSerializer.SerializeToNode(new {publicKey=key,bundle=first.Bundle,editor="",
            editorSignature=Array.Empty<byte>()},strict)!.AsObject();
        BuiltinServices.Distribution Read()=>profile.Deserialize<BuiltinServices.Distribution>(strict)!;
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

    // S-21, R-13, R-22. Only the optional proof changes on the real embedded workbench.
    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("mismatch")]
    public async Task S21_WorkbenchModesDoNotDependOnTheSkillSignature(string proof)
    {
        using var original=typeof(BuiltinServices).Assembly.GetManifestResourceStream("Longe.BundledCatalog");
        var catalog=JsonNode.Parse(original!)!.AsObject();
        switch (proof)
        {
            case "missing": Assert.True(catalog.Remove("skillsSignature")); break;
            case "malformed": catalog["skillsSignature"]="not-base64"; break;
            case "mismatch": catalog["skillsSignature"]=catalog["editorSignature"]!.DeepClone(); break;
        }
        var services=new BuiltinServices(home,()=>new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(catalog)));
        var included=Assert.Single(services.Included,b=>b.Home);
        await CheckWorkspaceBinding(services,included.Bundle,workbench:true,skills:proof=="valid");
    }

    // R-13, R-22. An unrelated signed application with the same services inherits neither capability.
    [Fact]
    public async Task S21_OtherApplicationDoesNotInheritTheWorkbenchSkills()
    {
        var other=Make("other",api:2,data:2,scopes:["sessions@1","agent@1","materials@1","documents@1","models@1"]);
        await CheckWorkspaceBinding(new BuiltinServices(home),other,workbench:false,skills:false);
    }

    private async Task CheckWorkspaceBinding(BuiltinServices services,SignedBundle bundle,bool workbench,bool skills)
    {
        await using var runtime=new HostRuntime();
        await runtime.StartAsync();
        await using var center=new ApplicationCenter(home,runtime,services);
        await center.StartAsync();
        var selected=Choose(center,bundle);
        await center.ApplyAsync(selected);
        var page=await center.OpenAsync(selected.Key);
        var list=(JsonElement)await center.InvokeAsync(Message(page,"skills"));
        Assert.Equal(skills,list.GetProperty("skills").GetArrayLength()>0);
        var sessions=(JsonElement)await center.InvokeAsync(Message(page));
        Assert.Empty(sessions.GetProperty("sessions").EnumerateArray());

        var session=Guid.NewGuid().ToString("N");
        ServiceRequest Call(string operation,object value)=>Message(page,operation) with
            {Input=JsonSerializer.SerializeToElement(value)};
        async Task<JsonElement> State()=>(JsonElement)await center.InvokeAsync(Call("snapshot",new {session}));
        await center.InvokeAsync(Call("create",new {session}));
        var state=await State();
        Assert.False(state.GetProperty("bound").GetBoolean());
        Assert.Equal(workbench,state.TryGetProperty("access",out var initial));
        if (workbench) Assert.Equal("ask",initial.GetString());
        var root=Directory.CreateDirectory(Path.Combine(home,"sample")).FullName;
        await center.DecideAsync(Call("project",new {session,root,expected=state.GetProperty("seq")}));
        state=await State();
        Assert.True(state.GetProperty("folder").GetBoolean());
        foreach (var mode in new[]{"plan","ask","acceptEdits","full"})
        {
            var change=Call("access",new {session,expected=state.GetProperty("seq"),mode});
            Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(()=>center.InvokeAsync(change))).Code);
            if (workbench)
            {
                await center.DecideAsync(change);
                state=await State();
                Assert.Equal(mode,state.GetProperty("access").GetString());
            }
            else
            {
                Assert.Equal("DENIED",(await Assert.ThrowsAsync<DeskError>(()=>center.DecideAsync(change))).Code);
                Assert.False((await State()).TryGetProperty("access",out _));
            }
        }
    }

    // R-22. Vary one half of the Host binding at a time. History ownership alone grants no tools.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task S21_WorkbenchRequiresBothPublisherAndCurrentDigest(bool samePublisher)
    {
        var services=new BuiltinServices(home);
        var bundled=Assert.Single(services.Included,b=>b.Home);
        var package=VerifiedPackage.Inspect(bundled.Bundle,bundled.PublicKey);
        var other=VerifiedPackage.Inspect(Make("other"),author.ExportSubjectPublicKeyInfo());
        var identity=samePublisher ? package.Owner : "ai.longe.workbench@"+other.KeyFingerprint;
        var digest=samePublisher ? other.Digest : package.Digest;
        var owner=new AppOwner(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity))),
            identity,Path.Combine(home,"sessions"));
        await using var scope=services.Bind(new(owner,1,digest,package.Application!.Capabilities,
            (_,_)=>throw new InvalidOperationException()));
        JsonElement Call(string op,object data,bool trusted=false)=>
            (JsonElement)scope.Invoke(op,JsonSerializer.SerializeToElement(data),trusted);
        Assert.Empty(Call("skills",new {}).GetProperty("skills").EnumerateArray());
        var session=Guid.NewGuid().ToString("N");
        Call("create",new {session});
        var snapshot=Call("snapshot",new {session});
        Assert.False(snapshot.TryGetProperty("access",out _));
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>
            Call("access",new {session,expected=snapshot.GetProperty("seq"),mode="plan"},true)).Code);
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
        var package=Make("previous",scopes:["sessions@1"],api:2,data:2,package:"ai.longe.workbench");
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
        var fresh=Choose(next,Assert.Single(services.Included,b=>b.Home).Bundle);
        Assert.NotEqual(prior.Key,fresh.Key);
        await next.ApplyAsync(fresh);
        var page=await next.OpenAsync(fresh.Key);
        var list=(JsonElement)await next.InvokeAsync(Message(page));
        Assert.Empty(list.GetProperty("sessions").EnumerateArray());
        Assert.Equal(archive,await next.ExportSessionsAsync(prior.Key));
    }

    // D-41, D-59. Real partitions and bindings. Only the workbench in this Host's own catalogue takes the
    // settings along. This unrelated test partition is not a bundled workbench identity, so its sessions stay
    // behind; D-59 adopts sessions only from the bundled workbench's own current or retired partitions.
    [Fact]
    public async Task D41_OnlyTheBundledWorkbenchKeepsProviderSettingsAcrossSigners()
    {
        var services=new BuiltinServices(home);
        string[] scopes=["sessions@1","agent@1","models@1"];
        var package=Make("previous",scopes:scopes,api:2,data:2,package:"ai.longe.workbench");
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
        var bundled=Choose(next,Assert.Single(services.Included,b=>b.Home).Bundle);
        await next.ApplyAsync(bundled);
        var page=await next.OpenAsync(bundled.Key);
        Assert.Equal(["deepseek"],await Routes(next,page));
        var list=(JsonElement)await next.InvokeAsync(Message(page));
        Assert.Empty(list.GetProperty("sessions").EnumerateArray());
        var chosen=Choose(next,Make("other",scopes:scopes,api:2,data:2));
        await next.ApplyAsync(chosen);
        Assert.Empty(await Routes(next,await next.OpenAsync(chosen.Key)));
    }

    // D-59. Bundled workbench sessions, drafts, attachments and artifacts live in a profile-fixed store and
    // adopt only the most recent prior bundled-workbench partition once. Authority and file-installed apps do not.
    [Fact]
    public async Task D59_BundledWorkbenchSessionsCarryAcrossRetiredSignersOnlyOnce()
    {
        const string olderIdentity="ai.longe.workbench@0070d912bbcfceec1e7be4ce4857496a6234bae68e55e018e44a5a72f9d49943";
        const string newerIdentity="ai.longe.workbench@71476cd2d0f31774585355cd934381a4d311cf88210371be2158ced6f4d959dd";
        const string laterIdentity="ai.longe.workbench@6c0fdf1cbb14ced1cf6d08f1729bc05d22a84e1bdc6a0ac53f5987719d6d14b5";
        var olderSession=Guid.NewGuid().ToString("N");
        var newerSession=Guid.NewGuid().ToString("N");
        var laterSession=Guid.NewGuid().ToString("N");
        var attachmentId=Guid.NewGuid().ToString("N");
        var attachmentText="附件内容 · attachment bytes";
        async Task<string> Seed(string identity,string session,string? draft,DateTime stamp,string? file=null)
        {
            var key=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            var path=Path.Combine(home,"applications",key);
            DevelopmentProfile.InitializeApp(path,new AppLabel(identity,"Agent 工作台"));
            var store=Path.Combine(path,"sessions-v1");
            await using (var desk=new AgentDesk(new DeskBinding(identity,store,1,new string('0',64),
                ["sessions@1","agent@1"],"",(_,_)=>Task.CompletedTask)))
            {
                desk.Invoke("create",JsonSerializer.SerializeToElement(new{session}),false);
                if (draft!=null)
                    desk.Invoke("draft",JsonSerializer.SerializeToElement(new{session,version=0,text=draft}),false);
                if (file!=null)
                    desk.Invoke("attach",JsonSerializer.SerializeToElement(new{session,id=attachmentId,version=draft==null ? 0 : 2,
                        name="note.txt",type="text/plain",size=Encoding.UTF8.GetByteCount(file),offset=0,
                        data=Convert.ToBase64String(Encoding.UTF8.GetBytes(file))}),false);
            }
            foreach (var item in Directory.GetFiles(store,"*.events",SearchOption.TopDirectoryOnly))
                File.SetLastWriteTimeUtc(item,stamp);
            Directory.SetLastWriteTimeUtc(store,stamp);
            return key;
        }
        var olderKey=await Seed(olderIdentity,olderSession,"older draft",DateTime.UtcNow.AddHours(-2));
        var newerKey=await Seed(newerIdentity,newerSession,"newer draft",DateTime.UtcNow,attachmentText);
        var services=new BuiltinServices(home);
        string currentOwner;
        string bundledKey;
        OpenedApplication? oldPage=null;
        await using (var runtime=new HostRuntime())
        {
            await runtime.StartAsync();
            await using var center=new ApplicationCenter(home,runtime,services);
            await center.StartAsync();
            var bundled=Choose(center,Assert.Single(services.Included,b=>b.Home).Bundle);
            bundledKey=bundled.Key;
            currentOwner=VerifiedPackage.Inspect(Assert.Single(services.Included,b=>b.Home).Bundle,
                Assert.Single(services.Included,b=>b.Home).PublicKey).Owner;
            await center.ApplyAsync(bundled);
            var page=await center.OpenAsync(bundled.Key);
            var list=(JsonElement)await center.InvokeAsync(Message(page));
            var sessions=list.GetProperty("sessions").EnumerateArray().Select(x=>x.GetProperty("session").GetString()!).ToArray();
            Assert.Equal([newerSession],sessions);
            var snapshot=(JsonElement)await center.InvokeAsync(Message(page,"snapshot") with
                {Input=JsonSerializer.SerializeToElement(new{session=newerSession})});
            Assert.Equal("newer draft",snapshot.GetProperty("draft").GetString());
            var attachments=snapshot.GetProperty("attachments");
            Assert.Equal(1,attachments.GetArrayLength());
            Assert.Equal(attachmentId,attachments[0].GetProperty("id").GetString());
            var attachment=(JsonElement)await center.InvokeAsync(Message(page,"attachment") with
                {Input=JsonSerializer.SerializeToElement(new{session=newerSession,id=attachmentId,offset=0})});
            Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes(attachmentText)),
                attachment.GetProperty("data").GetString());
            var live=await center.ExportSessionsAsync(bundled.Key);
            Assert.Contains("newer draft",live);
            Assert.Contains(currentOwner,live);
            Assert.DoesNotContain("older draft",live);
            Assert.Contains("older draft",await center.ExportSessionsAsync(olderKey));
            Assert.Contains("newer draft",await center.ExportSessionsAsync(newerKey));
            var other=Choose(center,Make("other",scopes:["sessions@1","agent@1"],api:2,data:2));
            await center.ApplyAsync(other);
            var otherPage=await center.OpenAsync(other.Key);
            Assert.Empty(((JsonElement)await center.InvokeAsync(Message(otherPage))).GetProperty("sessions").EnumerateArray());
            var denied=await Assert.ThrowsAsync<DeskError>(()=>center.InvokeAsync(Message(otherPage,"snapshot") with
                {Input=JsonSerializer.SerializeToElement(new{session=newerSession})}));
            Assert.Equal("NO_SESSION",denied.Code);
            // Keep the old page token to verify the next process refuses a stale lease.
            oldPage=page;
        }
        var fixedStore=Path.Combine(home,"workbench-sessions-v1");
        Assert.True(Directory.Exists(fixedStore));
        var fixedInfo=new DirectoryInfo(fixedStore);
        Assert.Equal(0, (int)(fixedInfo.UnixFileMode & ~(UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute)));
        var newerFiles=Directory.Exists(fixedStore) ? Directory.GetFiles(fixedStore,"*.events") : [];
        Assert.NotEmpty(newerFiles);
        Assert.All(newerFiles,f=>Assert.Equal(0,
            (int)(new FileInfo(f).UnixFileMode & ~(UnixFileMode.UserRead|UnixFileMode.UserWrite))));
        // A later retired partition must never replace the already adopted fixed store.
        await Seed(laterIdentity,laterSession,"later draft",DateTime.UtcNow.AddHours(2));
        await using (var runtime=new HostRuntime())
        {
            await runtime.StartAsync();
            await using var center=new ApplicationCenter(home,runtime,new BuiltinServices(home));
            await center.StartAsync();
            var stale=await Assert.ThrowsAsync<HostError>(()=>center.InvokeAsync(Message(oldPage!)));
            Assert.Equal("DENIED",stale.Code);
            var page=await center.OpenAsync(bundledKey);
            var list=(JsonElement)await center.InvokeAsync(Message(page));
            Assert.Equal([newerSession],list.GetProperty("sessions").EnumerateArray()
                .Select(x=>x.GetProperty("session").GetString()!).ToArray());
        }
    }

    // D-41, D-59. A profile that has not moved its provider settings yet: copying the sessions into the fixed
    // store must not change where the key of the bundled workbench is looked up. It stays in the partition
    // that saved it, under the signature that saved it.
    [Fact]
    public async Task D59_SessionCopyDoesNotMoveWhereEarlierProviderKeysAreKept()
    {
        if (OperatingSystem.IsWindows()) return;
        const string olderIdentity="ai.longe.workbench@71476cd2d0f31774585355cd934381a4d311cf88210371be2158ced6f4d959dd";
        var key=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(olderIdentity)));
        var path=Path.Combine(home,"applications",key);
        DevelopmentProfile.InitializeApp(path,new AppLabel(olderIdentity,"Agent 工作台"));
        var store=Path.Combine(path,"sessions-v1");
        await using (var desk=new AgentDesk(new DeskBinding(olderIdentity,store,1,new string('0',64),
            ["sessions@1","agent@1","models@1"],"",(_,_)=>Task.CompletedTask)))
        {
            desk.Invoke("create",JsonSerializer.SerializeToElement(new{session=Guid.NewGuid().ToString("N")}),false);
            desk.Invoke("provider",JsonSerializer.SerializeToElement(new{action="save",route="deepseek",profile=new{}}),true);
        }
        // Where the key was saved: the marker the old signature wrote next to its settings.
        var connection=Path.Combine(store,"connection");
        var marker=Path.Combine(connection,"provider-keys.json");
        File.WriteAllText(marker,"[\"deepseek\"]");
        File.SetUnixFileMode(marker,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        File.SetLastWriteTimeUtc(Path.Combine(connection,"providers.json"),DateTime.UtcNow.AddHours(-1));
        var services=new BuiltinServices(home);
        await using (var runtime=new HostRuntime())
        {
            await runtime.StartAsync();
            await using var center=new ApplicationCenter(home,runtime,services);
            await center.StartAsync();
            var bundled=Choose(center,Assert.Single(services.Included,b=>b.Home).Bundle);
            await center.ApplyAsync(bundled);
            var page=await center.OpenAsync(bundled.Key);
            var routes=((JsonElement)await center.DecideAsync(Message(page,"providers") with
                {Input=JsonSerializer.SerializeToElement(new{})})).GetProperty("providers");
            Assert.Equal(["deepseek"],routes.EnumerateArray().Select(p=>p.GetProperty("route").GetString()!).ToArray());
        }
        Assert.True(Directory.Exists(Path.Combine(home,"workbench-sessions-v1")));
        // ProviderHub.Place: SHA-256 of the camelCase JSON {identity, folder, provider}; macOS names /var as /private/var.
        var folder=OperatingSystem.IsMacOS() && connection.StartsWith("/var/",StringComparison.Ordinal) ? "/private"+connection : connection;
        var expected=Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new {Identity=olderIdentity,folder,provider="deepseek"},new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping})));
        var places=JsonSerializer.Deserialize<Dictionary<string,string>>(
            File.ReadAllText(Path.Combine(home,"model-providers-v1","provider-key-places.json")))!;
        Assert.Equal(expected,places["deepseek"]);
    }

    // D-59. Explicit LONGE_DEV_PORT wins (0 means ephemeral); otherwise only the default profile pins 17310.
    [Fact]
    public void D59_DefaultProfilePortResolutionDoesNotTouchUserProfile()
    {
        var userProfile=Path.Combine(Path.GetTempPath(),"longe-user-profile-"+Guid.NewGuid().ToString("N"));
        var defaultHome=Path.Combine(userProfile,".local","share","longe-host","development");
        var customHome=Path.Combine(Path.GetTempPath(),"longe-custom-profile-"+Guid.NewGuid().ToString("N"));
        Assert.Equal(DevelopmentProfile.DefaultPort,DevelopmentProfile.ResolvePort(defaultHome,null,userProfile));
        Assert.Equal(0,DevelopmentProfile.ResolvePort(customHome,null,userProfile));
        Assert.Equal(0,DevelopmentProfile.ResolvePort(defaultHome,"0",userProfile));
        Assert.Equal(17311,DevelopmentProfile.ResolvePort(defaultHome,"17311",userProfile));
        Assert.Equal(17312,DevelopmentProfile.ResolvePort(customHome,"17312",userProfile));
        foreach (var bad in new[]{"80","65536","abc","-1",""})
            Assert.Throws<InvalidOperationException>(()=>DevelopmentProfile.ResolvePort(defaultHome,bad,userProfile));
    }

    // D-59. A damaged latest candidate is reported, never silently skipped in favor of an older partition.
    [Fact]
    public void D59_DamagedLatestCandidateIsReportedInsteadOfFallingBack()
    {
        if (OperatingSystem.IsWindows()) return;
        const string olderIdentity="ai.longe.workbench@0070d912bbcfceec1e7be4ce4857496a6234bae68e55e018e44a5a72f9d49943";
        const string newerIdentity="ai.longe.workbench@71476cd2d0f31774585355cd934381a4d311cf88210371be2158ced6f4d959dd";
        string Folder(string identity)=>Path.Combine(home,"applications",
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
        foreach (var (identity,stamp,damaged) in new[]
        {
            (olderIdentity,DateTime.UtcNow.AddHours(-2),false),
            (newerIdentity,DateTime.UtcNow,true)
        })
        {
            var path=Folder(identity);
            DevelopmentProfile.InitializeApp(path,new AppLabel(identity,"Agent 工作台"));
            var sessions=Path.Combine(path,"sessions-v1");
            Directory.CreateDirectory(sessions,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var events=Path.Combine(sessions,"synthetic.events");
            File.WriteAllText(events,"{}\n");
            File.SetUnixFileMode(events,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            File.SetLastWriteTimeUtc(events,stamp);
            Directory.SetLastWriteTimeUtc(sessions,stamp);
            if (damaged) File.CreateSymbolicLink(Path.Combine(sessions,"link"),events);
        }
        var services=new BuiltinServices(home);
        var bundle=Assert.Single(services.Included,b=>b.Home);
        var owner=VerifiedPackage.Inspect(bundle.Bundle,bundle.PublicKey).Owner;
        var failure=Assert.Throws<HostError>(()=>services.Store(home,owner,Path.Combine(home,"fallback")));
        Assert.Equal("UNAVAILABLE",failure.Code);
        Assert.False(Directory.Exists(Path.Combine(home,"workbench-sessions-v1")));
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
    public void D67_ExtendedShellPreferencesPatchValidateAndLoadLegacyProfiles()
    {
        // Legacy profile containing only ShowTutorial + Revision loads cleanly with D-67 defaults.
        File.WriteAllText(Path.Combine(home,"shell-preferences-v1.json"),"{\"showTutorial\":true,\"revision\":3}\n");
        var ui=new ShellSettings(home);
        var loaded=ui.Read();
        Assert.Equal((true,3L,(string?)null,true,true,"standard","enter",13),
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

    // D-149, R-10, R-22. Host-vouched bundled workbench keeps chat model selection across bundled
    // upgrades (key rotation, generation bump, digest change); unverified packages and file-installed
    // apps do not.
    [Fact]
    public async Task D149_BundledWorkbenchUpgradeKeepsChatModelConsentAndBlocksUnverifiedPackage()
    {
        string[] scopes=["sessions@1","agent@1","models@1"];
        using var key1=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var key2=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bundle1=Make("workbench-v1",scopes:scopes,api:2,data:2,other:key1,package:"ai.longe.workbench");
        var bundle2=Make("workbench-v2",scopes:scopes,api:2,data:2,other:key2,package:"ai.longe.workbench");
        var pkg1=VerifiedPackage.Inspect(bundle1,key1.ExportSubjectPublicKeyInfo());
        var pkg2=VerifiedPackage.Inspect(bundle2,key2.ExportSubjectPublicKeyInfo());
        var unverified=VerifiedPackage.Inspect(Make("workbench-tampered",scopes:scopes,api:2,data:2,other:key2,package:"ai.longe.workbench"),
            key2.ExportSubjectPublicKeyInfo());
        var webJson=new JsonSerializerOptions(JsonSerializerDefaults.Web);
        MemoryStream Catalog(ECDsa key,SignedBundle bundle)=>new(JsonSerializer.SerializeToUtf8Bytes(new
        {
            publicKey=key.ExportSubjectPublicKeyInfo(),
            bundle,
            editor="",
            editorSignature=Array.Empty<byte>()
        },webJson));
        var session=Guid.NewGuid().ToString("N");
        var store=Path.Combine(home,"workbench-sessions-v1");
        static AppOwner OwnerOf(string identity,string storePath)=>new(
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity))),identity,storePath);
        static JsonElement Call(IScopedServices scope,string op,object data,bool trusted=false)=>
            (JsonElement)scope.Invoke(op,JsonSerializer.SerializeToElement(data),trusted);

        var services1=new BuiltinServices(home,()=>Catalog(key1,bundle1));
        await using (var scope1=services1.Bind(new(OwnerOf(pkg1.Owner,store),1,pkg1.Digest,scopes,(_,_)=>Task.CompletedTask)))
        {
            Call(scope1,"provider",new {action="save",route="one",profile=new {kind="openai-compatible",
                baseURL="http://127.0.0.1:1/v1",models=new object[]{new {id="m"}}}},true);
            Call(scope1,"create",new {session});
            var seq=Call(scope1,"snapshot",new {session}).GetProperty("seq").GetInt64();
            Call(scope1,"route",new {session,expected=seq,model="one/m",references=Array.Empty<long>(),external=true},true);
            Assert.True(Call(scope1,"snapshot",new {session}).GetProperty("authorized").GetBoolean());
        }

        // Edition 2: new publisher key, new generation and new package digest, vouched by Host catalogue.
        var services2=new BuiltinServices(home,()=>Catalog(key2,bundle2));
        var earlier=new[]{OwnerOf(pkg1.Owner,Path.Combine(home,"applications",OwnerOf(pkg1.Owner,store).Key,"sessions-v1"))};
        await using (var scope2=services2.Bind(new(OwnerOf(pkg2.Owner,store),2,pkg2.Digest,scopes,(_,_)=>Task.CompletedTask) {Earlier=earlier}))
        {
            var snap=Call(scope2,"snapshot",new {session});
            Assert.True(snap.GetProperty("authorized").GetBoolean());
            Assert.Equal("one/m",snap.GetProperty("model").GetString());
        }

        // Same publisher key as Edition 2, but wrong digest (currentWorkbench=false): must NOT inherit consent.
        await using (var badScope=services2.Bind(new(OwnerOf(pkg2.Owner,store),2,unverified.Digest,scopes,(_,_)=>Task.CompletedTask) {Earlier=earlier}))
        {
            var badSnap=Call(badScope,"snapshot",new {session});
            Assert.False(badSnap.GetProperty("authorized").GetBoolean());
            Call(badScope,"draft",new {session,version=badSnap.GetProperty("draftVersion").GetInt64(),text="blocked"});
            badSnap=Call(badScope,"snapshot",new {session});
            Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>Call(badScope,"submit",new
            {
                session,request=Guid.NewGuid().ToString("N"),expected=badSnap.GetProperty("seq").GetInt64(),
                draftVersion=badSnap.GetProperty("draftVersion").GetInt64(),
                revision=badSnap.GetProperty("revision").GetString()!,model="one/m",text="blocked",write=false
            })).Code);
        }

        // File-installed third-party app still requires re-confirmation on upgrade (generation/digest change).
        var thirdPartyBundle=Make("third-party-v1",scopes:scopes,api:2,data:2);
        var thirdPartyV2=Make("third-party-v2",scopes:scopes,api:2,data:2);
        var tp1=VerifiedPackage.Inspect(thirdPartyBundle,author.ExportSubjectPublicKeyInfo());
        var tp2=VerifiedPackage.Inspect(thirdPartyV2,author.ExportSubjectPublicKeyInfo());
        var tpStore=Path.Combine(home,"third-party-sessions");
        var tpSession=Guid.NewGuid().ToString("N");
        await using (var tpScope1=services2.Bind(new(OwnerOf(tp1.Owner,tpStore),1,tp1.Digest,scopes,(_,_)=>Task.CompletedTask)))
        {
            Call(tpScope1,"provider",new {action="save",route="one",profile=new {kind="openai-compatible",
                baseURL="http://127.0.0.1:1/v1",models=new object[]{new {id="m"}}}},true);
            Call(tpScope1,"create",new {session=tpSession});
            var seq=Call(tpScope1,"snapshot",new {session=tpSession}).GetProperty("seq").GetInt64();
            Call(tpScope1,"route",new {session=tpSession,expected=seq,model="one/m",references=Array.Empty<long>(),external=true},true);
            Assert.True(Call(tpScope1,"snapshot",new {session=tpSession}).GetProperty("authorized").GetBoolean());
        }
        await using (var tpScope2=services2.Bind(new(OwnerOf(tp1.Owner,tpStore),2,tp2.Digest,scopes,(_,_)=>Task.CompletedTask)))
        {
            var tpSnap=Call(tpScope2,"snapshot",new {session=tpSession});
            Assert.False(tpSnap.GetProperty("authorized").GetBoolean());
            Call(tpScope2,"draft",new {session=tpSession,version=tpSnap.GetProperty("draftVersion").GetInt64(),text="blocked"});
            tpSnap=Call(tpScope2,"snapshot",new {session=tpSession});
            Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>Call(tpScope2,"submit",new
            {
                session=tpSession,request=Guid.NewGuid().ToString("N"),expected=tpSnap.GetProperty("seq").GetInt64(),
                draftVersion=tpSnap.GetProperty("draftVersion").GetInt64(),
                revision=tpSnap.GetProperty("revision").GetString()!,model="one/m",text="blocked",write=false
            })).Code);
        }
    }
}
