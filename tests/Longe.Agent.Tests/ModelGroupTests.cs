using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Agent;

namespace Longe.Agent.Tests;

// D-35, T-41. Automatic routing and the model a conversation keeps for itself.
public sealed class ModelGroupTests
{
    private static ModelGroup Group(string strategy,params GroupSource[] sources)=>new("g1","日常",null,strategy,sources,[]);
    private static GroupSource Source(string provider,string tier="primary",int weight=1,bool off=false)=>new(provider,"m",off,weight,tier);
    private static SourceFacts[] Ready(int count)=>Enumerable.Range(0,count).Select(_=>new SourceFacts()).ToArray();

    [Fact]
    public void OrderTakesTheFirstUsableSourceAndExplainsTheRest()
    {
        var group=Group("order",Source("a",off:true),Source("b"),Source("c"),Source("d"));
        var facts=Ready(4);
        facts[1]=new("limited",DateTimeOffset.UnixEpoch);
        var pick=GroupPicker.Pick(group,facts,new(),"d/m");
        Assert.Equal(2,pick.Index);
        Assert.Equal(["off","limited","order","standby"],pick.Trace.Select(t=>t.Why));
        Assert.Null(GroupPicker.Pick(group,facts.Select(_=>new SourceFacts("noKey")).ToArray(),new(),null).Index);
    }

    [Fact]
    public void AutomaticUsesTheNextTierOnlyWhenEveryEarlierOneIsOut()
    {
        var group=Group("auto",Source("a"),Source("b"),Source("c","secondary"),Source("d","fallback"));
        var facts=Ready(4);
        Assert.Equal(["balance","standby","secondaryReserve","tierReserve"],
            GroupPicker.Pick(group,facts,new(),null).Trace.Select(t=>t.Why));
        facts[0]=new(Running:1);
        var busy=GroupPicker.Pick(group,facts,new(),null);
        Assert.Equal((1,"lessBusy"),(busy.Index,busy.Trace[1].Why));
        facts[0]=facts[1]=new("unstable");
        Assert.Equal(2,GroupPicker.Pick(group,facts,new(),null).Index);
        facts[2]=new("refused");
        Assert.Equal("tierFallback",GroupPicker.Pick(group,facts,new(),null).Trace[3].Why);
    }

    [Fact]
    public void AutomaticKeepsTheConversationsSourceUnlessItIsClearlyWorse()
    {
        var group=Group("auto",Source("a"),Source("b"));
        Assert.Equal(1,GroupPicker.Pick(group,Ready(2),new(),"b/m").Index);
        Assert.Equal(1,GroupPicker.Pick(group,[new(),new(Failures:1)],new(),"b/m").Index);
        Assert.Equal(0,GroupPicker.Pick(group,[new(),new(Failures:2)],new(),"b/m").Index);
        // Equal sources take turns between conversations.
        Assert.Equal(1,GroupPicker.Pick(group,Ready(2),new() {Last="a/m"},null).Index);
    }

    [Fact]
    public void RotationDrainingAndWeightsSpreadConversations()
    {
        var three=new[]{Source("a"),Source("b"),Source("c")};
        Assert.Equal(0,GroupPicker.Pick(Group("rotate",three),Ready(3),new() {Last="c/m"},null).Index);
        Assert.Equal(2,GroupPicker.Pick(Group("rotate",three),Ready(3),new() {Last="b/m"},null).Index);
        Assert.Equal(1,GroupPicker.Pick(Group("drain",three),Ready(3),new() {Last="b/m"},null).Index);
        var memory=new GroupMemory();
        var weighted=Group("weighted",Source("a",weight:3),Source("b"));
        var seen=Enumerable.Range(0,8).Select(_=>
        {
            var id=weighted.Sources[GroupPicker.Pick(weighted,Ready(2),memory,null).Index!.Value].Id;
            memory.Counts[id]=memory.Counts.GetValueOrDefault(id)+1;
            return id;
        }).ToArray();
        Assert.Equal(6,seen.Count(x=>x=="a/m"));
    }

    [Fact]
    public void ASourceTooSmallForTheConversationIsTheLastResort()
    {
        var group=Group("order",Source("a"),Source("b"));
        var pick=GroupPicker.Pick(group,[new(Fits:false),new()],new(),null);
        Assert.Equal(1,pick.Index);
        Assert.Equal("capacity",pick.Trace[0].Why);
        Assert.Equal(0,GroupPicker.Pick(group,[new(Fits:false),new("limited")],new(),null).Index);
    }

    [Fact]
    public void HoursAcrossMidnightBelongToTheDayTheyStart()
    {
        var friday=new GroupHours(22*60,8*60,[5],"g2");
        Assert.True(friday.Covers(new(2026,12,18,23,0,0)));   // Friday night
        Assert.True(friday.Covers(new(2026,12,19,7,59,0)));   // Saturday morning
        Assert.False(friday.Covers(new(2026,12,18,7,0,0)));   // Friday morning belongs to Thursday
        Assert.False(friday.Covers(new(2026,12,19,8,0,0)));
    }

    [Theory]
    [InlineData("medium","low")]
    [InlineData("max","high")]
    [InlineData("high","high")]
    public void EffortFallsToTheNearestOfferedLevel(string wanted,string expected)=>
        Assert.Equal(expected,ModelGroup.Nearest(wanted,["off","low","high"]));

    [Theory]
    [InlineData("{\"id\":\"g\",\"name\":\"\"}")]
    [InlineData("{\"id\":\"g:1\",\"name\":\"x\"}")]
    [InlineData("{\"id\":\"g\",\"name\":\"x\",\"strategy\":\"cheapest\"}")]
    [InlineData("{\"id\":\"g\",\"name\":\"x\",\"sources\":[{\"provider\":\"a\",\"model\":\"m\"},{\"provider\":\"a\",\"model\":\"m\"}]}")]
    [InlineData("{\"id\":\"g\",\"name\":\"x\",\"sources\":[{\"provider\":\"a\",\"model\":\"m\",\"weight\":0}]}")]
    [InlineData("{\"id\":\"g\",\"name\":\"x\",\"hours\":[{\"from\":60,\"to\":60,\"group\":\"h\"}]}")]
    [InlineData("{\"id\":\"g\",\"name\":\"x\",\"hours\":[{\"from\":60}]}")]
    [InlineData("{\"id\":\"g\",\"name\":\"x\",\"hours\":[{\"from\":60,\"to\":120,\"group\":\"h\",\"apiKey\":\"k\"}]}")]
    [InlineData("{\"id\":\"g\",\"name\":\"x\",\"hours\":[{\"from\":60,\"to\":120,\"days\":5,\"group\":\"h\"}]}")]
    [InlineData("{\"id\":\"g\",\"name\":\"x\",\"sources\":{}}")]
    [InlineData("{\"id\":\"g\",\"name\":7}")]
    [InlineData("{\"id\":\"g\",\"name\":\"x\",\"apiKey\":\"k\"}")]
    public void BrokenGroupsAreRejected(string json)=>
        Assert.Throws<ProviderSettingsException>(()=>ModelGroup.Parse(JsonNode.Parse(json)));

    [Fact]
    public void SettingsKeepGroupsOrderAndVisibility()
    {
        var s=ProviderSettings.Parse("""
            {"version":1,"providers":{"deepseek":{"disabledModels":["deepseek-v4-pro"]},"openai":{"suspended":true}},
             "groups":[{"id":"g1","name":"日常","sources":[{"provider":"deepseek","model":"deepseek-flash","tier":"secondary"}]}],
             "default":{"group":"g1","reasoningEffort":"high"}}
            """u8.ToArray());
        var again=ProviderSettings.Parse(s.WithOrder(["openai","deepseek"]).Serialize());
        Assert.Equal(["openai","deepseek"],again.Providers.Select(p=>p.Key));
        Assert.Equal("group:g1",again.Default!.Id);
        Assert.Equal("secondary",again.Group("g1")!.Sources[0].Tier);
        Assert.True(again.Profiles["openai"].Suspended);
        Assert.Empty(again.Profiles["deepseek"].DisabledModels);
        Assert.False(again.Profiles["deepseek"].ModelVisibility["deepseek-v4-pro"]);
        using var serialized=JsonDocument.Parse(again.Serialize());
        Assert.Equal(2,serialized.RootElement.GetProperty("version").GetInt32());
        // Visibility and pausing do not change where requests go.
        Assert.Equal(ProviderSettings.Empty.With("deepseek",new JsonObject()).Profiles["deepseek"].Fingerprint,
            again.Profiles["deepseek"].Fingerprint);
        Assert.Null(again.WithoutGroup("g1").Default);
        Assert.Throws<ProviderSettingsException>(()=>s.WithOrder(["openai"]));
    }

    [Fact]
    public void V2SeparatesCatalogDefaultsVisibilityOverridesAndAdmission()
    {
        var s=ProviderSettings.Parse("""
            {"version":2,"providers":{"custom":{"kind":"openai-compatible","baseURL":"https://gateway.example.com/v1",
             "disabledModels":["blocked"],"modelVisibility":{"shown":true},
             "models":[{"id":"shown","defaultEnabled":false},{"id":"hidden","defaultEnabled":false},{"id":"blocked"}]}}}
            """u8.ToArray());
        var profile=s.Profiles["custom"];
        Assert.True(profile.IsVisible(ModelCatalog.Resolve(profile,"shown")!));
        Assert.False(profile.IsVisible(ModelCatalog.Resolve(profile,"hidden")!));
        Assert.Equal(["blocked"],profile.DisabledModels);
        Assert.DoesNotContain("blocked",profile.ModelVisibility.Keys);
        using var serialized=JsonDocument.Parse(s.Serialize());
        Assert.Equal(2,serialized.RootElement.GetProperty("version").GetInt32());
        Assert.True(serialized.RootElement.GetProperty("providers").GetProperty("custom")
            .GetProperty("modelVisibility").GetProperty("shown").GetBoolean());
    }

    private sealed class Endpoint : IAsyncDisposable
    {
        private readonly HttpListener server;
        private readonly Task loop;
        internal readonly Uri Base;
        internal int Status=200;
        internal bool AbortMidStream;
        // IsListening may still be true when Close cancels the pending accept, so the loop needs its own flag.
        private volatile bool closing;
        internal readonly ConcurrentQueue<string> Seen=new();
        internal Endpoint(string answer)
        {
            (server, Base) = LoopbackHttpFixture.Start();
            loop=Task.Run(async ()=>
            {
                try
                {
                    while (server.IsListening)
                    {
                        var context=await server.GetContextAsync();
                        using var reply=context.Response;
                        using var reader=new StreamReader(context.Request.InputStream);
                        Seen.Enqueue(await reader.ReadToEndAsync());
                        reply.StatusCode=Status;
                        if (Status!=200) continue;
                        reply.ContentType="text/event-stream";
                        if (AbortMidStream)
                        {
                            await reply.OutputStream.WriteAsync(Wire.Utf8.GetBytes(
                                "data: "+TestWire.Text(new {choices=new[]{new {index=0,delta=new {content="半截"}}}})+"\n\n"));
                            await reply.OutputStream.FlushAsync();
                            reply.Abort();
                            continue;
                        }
                        await reply.OutputStream.WriteAsync(Wire.Utf8.GetBytes(
                            "data: "+TestWire.Text(new {choices=new[]{new {index=0,delta=new {content=answer},finish_reason="stop"}}})+
                            "\n\ndata: [DONE]\n\n"));
                    }
                }
                catch (Exception ex) when (closing && ex is (HttpListenerException or ObjectDisposedException)) { }
            });
        }
        public async ValueTask DisposeAsync() { closing=true; try { server.Close(); } catch (HttpListenerException) { } await loop; }
    }

    private static async Task<TestSession> Desk(Endpoint a,Endpoint b)
    {
        var t=new TestSession();
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],directory:new ProviderHub(t.App,_=>new FixtureSecret()));
        foreach (var (route,endpoint) in new[]{("one",a),("two",b)})
            t.Call("provider",new {action="save",route,profile=new {kind="openai-compatible",baseURL=endpoint.Base+"v1",
                models=new object[]{new {id="m",reasoningEfforts=new[]{"low","high"},defaultReasoningEffort="low"}}}},true);
        t.Call("provider",new {action="group",group=new {id="g1",name="日常",strategy="order",effort="high",
            sources=new[]{new {provider="one",model="m"},new {provider="two",model="m"}}}},true);
        return t;
    }

    // D-136, S-12. Rebuild the desk and provider hub, retaining only the on-disk profile.
    private static async Task Reopen(TestSession t,DeskBinding? binding=null)
    {
        await t.Desk.DisposeAsync();
        var app=binding ?? t.App;
        t.Desk=new AgentDesk(app,[new PracticeModel()],directory:new ProviderHub(app,_=>new FixtureSecret()));
    }

    [Theory]
    [InlineData("one/m")]
    [InlineData("group:g1")]
    public async Task RestartResumesOnlyTheChosenHistoryWithoutChangingTheDefault(string model)
    {
        await using var one=new Endpoint("reply-one");
        await using var two=new Endpoint("reply-two");
        await using var t=await Desk(one,two);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Route("two/m",[],true);
        t.Send("private-to-two");
        await t.Wait();
        t.Route(model,[],true);
        t.Send("first-on-one");
        await t.Wait();
        t.Call("route",new {session=t.Id,expected=t.Seq,model,references=Array.Empty<long>(),
            external=true,setReasoningEffort=true,reasoningEffort="low"},true);
        t.Save("second-on-one");
        var original=t.Id;
        var next=Wire.Id();
        t.Call("create",new {session=next});
        t.Id=next;
        Assert.Equal(model,t.Snapshot().GetProperty("model").GetString());
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Route("two/m",[],true);
        await Reopen(t);
        t.Id=next;
        Assert.True(t.Snapshot().GetProperty("authorized").GetBoolean());
        t.Id=original;
        var state=t.Snapshot();
        Assert.True(state.GetProperty("authorized").GetBoolean());
        Assert.Equal("low",state.GetProperty("naming").GetProperty("effort").GetString());
        Assert.Equal("second-on-one",state.GetProperty("draft").GetString());
        Assert.Single(one.Seen);
        Assert.Single(two.Seen);
        t.Send("second-on-one");
        await t.Wait();
        await Reopen(t);
        t.Send("third-on-one");
        await t.Wait();
        Assert.Equal(3,one.Seen.Count);
        var payload=one.Seen.Last();
        Assert.Contains("first-on-one",payload);
        Assert.Contains("second-on-one",payload);
        Assert.Contains("third-on-one",payload);
        Assert.DoesNotContain("private-to-two",payload);
        Assert.DoesNotContain("reply-two",payload);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        Assert.Equal("two/m",t.Snapshot().GetProperty("model").GetString());
    }

    // S-12, R-21. The same settings, a removed fallback or another model of a provider already in the
    // group reach nothing new, so none of them may force another choice.
    [Theory]
    [InlineData("same")]
    [InlineData("same-provider")]
    [InlineData("narrow")]
    [InlineData("materials")]
    [InlineData("no-external")]
    public async Task RestartHonorsExactlyTheExistingSendScope(string action)
    {
        await using var one=new Endpoint("one");
        await using var two=new Endpoint("two");
        await using var t=await Desk(one,two);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        object Source(string provider,string model)=>new {provider,model};
        void Group(params object[] sources)=>t.Call("provider",new {action="group",group=new {id="g1",name="日常",sources}},true);
        if (action=="same-provider")
        {
            t.Call("provider",new {action="save",route="one",profile=new {kind="openai-compatible",baseURL=one.Base+"v1",
                models=new object[]{new {id="m"},new {id="n"}}}},true);
            Group(Source("one","m"));
        }
        t.Route(action is "narrow" or "same-provider" ? "group:g1" : "one/m",[],true);
        if (action=="same")
            t.Call("provider",new {action="save",route="one",profile=new {kind="openai-compatible",baseURL=one.Base+"v1",
                models=new object[]{new {id="m",reasoningEfforts=new[]{"low","high"},defaultReasoningEffort="low"}}}},true);
        else if (action=="narrow")
            Group(Source("one","m"));
        else if (action=="same-provider")
            Group(Source("one","m"),Source("one","n"));
        else t.Grant(write:false,external:action=="materials");
        var expected=action!="no-external";
        Assert.Equal(expected,t.Snapshot().GetProperty("authorized").GetBoolean());
        await Reopen(t);
        var state=t.Snapshot();
        Assert.Equal(expected,state.GetProperty("authorized").GetBoolean());
        Assert.Empty(state.GetProperty("sources").EnumerateArray());
        Assert.Empty(one.Seen);
        Assert.Empty(two.Seen);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("archive")]
    [InlineData("other-owner")]
    [InlineData("generation")]
    [InlineData("package")]
    [InlineData("key")]
    [InlineData("suspend")]
    [InlineData("address")]
    [InlineData("group")]
    [InlineData("hours")]
    public async Task RestartDoesNotReviveWithdrawnModelConsent(string change)
    {
        await using var one=new Endpoint("one");
        await using var two=new Endpoint("two");
        await using var t=await Desk(one,two);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        void Provider(object input)=>t.Call("provider",input,true);
        void Save(Endpoint endpoint)=>Provider(new {action="save",route="one",profile=new {kind="openai-compatible",
            baseURL=endpoint.Base+"v1",models=new object[]{new {id="m",reasoningEfforts=new[]{"low","high"},defaultReasoningEffort="low"}}}});
        void Group(params string[] ids)=>Provider(new {action="group",group=new {id="g1",name="日常",strategy="order",effort="high",
            sources=ids.Select(provider=>new {provider,model="m"})}});
        // R-21. The exception names another group, whose own sources can change without touching this one.
        void Night(string provider)=>Provider(new {action="group",group=new {id="g2",name="夜间",
            sources=new[]{new {provider,model="m"}}}});
        if (change=="group") Group("one");
        if (change=="hours")
        {
            Night("one");
            Provider(new {action="group",group=new {id="g1",name="日常",sources=new[]{new {provider="one",model="m"}},
                hours=new[]{new {from=0,to=1,days=new[]{0},group="g2"}}}});
        }
        t.Route(change is "group" or "hours" ? "group:g1" : "one/m",[],true);
        await Reopen(t);
        // Provider edits must apply to unopened sessions too, including change-and-undo.
        switch (change)
        {
            case "revoke": t.Call("revoke",new {session=t.Id},true); break;
            case "archive":
                foreach (var action in new[]{"archive","restore"}) t.Call("organize",new {session=t.Id,expected=t.Seq,action});
                break;
            case "suspend":
                foreach (var enabled in new[]{false,true}) Provider(new {action="suspend",route="one",enabled});
                break;
            case "key":
                Provider(new {action="key",route="one",secret=Wire.Id()});
                Provider(new {action="clearKey",route="one"});
                break;
            case "address": Save(two); Save(one); break;
            case "group": Group("one","two"); Group("one"); break;
            case "hours": Night("two"); Night("one"); break;
        }
        await Reopen(t,change switch
        {
            "other-owner"=>t.App with {Identity="new-owner",Owners=[t.App.Identity]},
            "generation"=>t.App with {Generation=t.App.Generation+1},
            "package"=>t.App with {PackageHash="changed"},
            _=>t.App
        });
        Assert.False(t.Snapshot().GetProperty("authorized").GetBoolean());
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Send("blocked")).Code);
        Assert.Equal("blocked",t.Snapshot().GetProperty("draft").GetString());
        Assert.Empty(one.Seen);
        Assert.Empty(two.Seen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrDamagedConsentRequiresOnlyOneNewChoice(bool damaged)
    {
        await using var one=new Endpoint("one");
        await using var two=new Endpoint("two");
        await using var t=await Desk(one,two);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Route("one/m",[],true);
        t.Send("original");
        await t.Wait();
        var child=Wire.Id();
        t.Call("fork",new {session=t.Id,expected=t.Seq,child});
        await Reopen(t);
        Assert.False(t.Call("snapshot",new {session=child}).GetProperty("authorized").GetBoolean());
        Assert.True(t.Snapshot().GetProperty("authorized").GetBoolean());
        var versions=Path.Combine(t.Store,"connection","chat-selection-versions.json");
        if (damaged) File.WriteAllText(versions,"{"); else File.Delete(versions);
        await Reopen(t);
        Assert.False(t.Snapshot().GetProperty("authorized").GetBoolean());
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Send("draft")).Code);
        t.Route("one/m",[],true);
        await Reopen(t);
        Assert.True(t.Snapshot().GetProperty("authorized").GetBoolean());
        Assert.Equal("draft",t.Snapshot().GetProperty("draft").GetString());
        Assert.Single(one.Seen);
        Assert.Empty(two.Seen);
    }

    // D-149, S-12, R-10. Upgrading the Host-vouched bundled workbench (dev key rotation,
    // generation bump or package digest change) preserves the session's chat model selection.
    [Theory]
    [InlineData("one/m")]
    [InlineData("group:g1")]
    public async Task BundledWorkbenchUpgradeKeepsChatModelConsent(string model)
    {
        await using var one=new Endpoint("reply-one");
        await using var two=new Endpoint("reply-two");
        await using var t=new TestSession();
        var sharedProviders=new ProviderStore(Path.Combine(t.Root,"shared-providers"),[]);
        var bundled=t.App with {Providers=sharedProviders,BundledWorkbench=true};
        await Reopen(t,bundled);
        foreach (var (route,endpoint) in new[]{("one",one),("two",two)})
            t.Call("provider",new {action="save",route,profile=new {kind="openai-compatible",baseURL=endpoint.Base+"v1",
                models=new object[]{new {id="m",reasoningEfforts=new[]{"low","high"},defaultReasoningEffort="low"}}}},true);
        t.Call("provider",new {action="group",group=new {id="g1",name="日常",strategy="order",effort="high",
            sources=new[]{new {provider="one",model="m"},new {provider="two",model="m"}}}},true);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Route("two/m",[],true);
        t.Send("private-to-two");
        await t.Wait();
        t.Route(model,[],true);
        t.Send("first-on-one");
        await t.Wait();
        t.Call("route",new {session=t.Id,expected=t.Seq,model,references=Array.Empty<long>(),
            external=true,setReasoningEffort=true,reasoningEffort="low"},true);
        t.Save("after-upgrade");

        var upgrades=new[]
        {
            bundled with {Identity="ai.longe.workbench@rotated-key",Owners=[bundled.Identity]},
            bundled with {Generation=bundled.Generation+1},
            bundled with {PackageHash="upgraded-package-hash"},
            bundled with {Identity="ai.longe.workbench@next-key",Generation=bundled.Generation+2,
                PackageHash="next-package-hash",Owners=[bundled.Identity,"ai.longe.workbench@rotated-key"]}
        };
        foreach (var nextApp in upgrades)
        {
            await Reopen(t,nextApp);
            var state=t.Snapshot();
            Assert.True(state.GetProperty("authorized").GetBoolean());
            Assert.Equal("low",state.GetProperty("naming").GetProperty("effort").GetString());
            Assert.Equal("after-upgrade",state.GetProperty("draft").GetString());
            Assert.Single(one.Seen);
            Assert.Single(two.Seen);
        }
        t.Send("after-upgrade");
        await t.Wait();
        Assert.Equal(2,one.Seen.Count);
        var payload=one.Seen.Last();
        Assert.Contains("first-on-one",payload);
        Assert.Contains("after-upgrade",payload);
        Assert.DoesNotContain("private-to-two",payload);
        Assert.DoesNotContain("reply-two",payload);
    }

    // D-149, R-10, R-21, R-22. Bundled workbench upgrades never override revocations, widened
    // destinations, unverified packages, or pre-D-149 non-bundled receipts.
    [Theory]
    [InlineData("revoke")]
    [InlineData("archive")]
    [InlineData("key")]
    [InlineData("suspend")]
    [InlineData("address")]
    [InlineData("group")]
    [InlineData("hours")]
    [InlineData("unverified-package")]
    [InlineData("legacy-non-bundled")]
    public async Task BundledWorkbenchUpgradeStillHonorsRevocationsAndIsolatesUnverifiedPackages(string change)
    {
        await using var one=new Endpoint("one");
        await using var two=new Endpoint("two");
        await using var t=new TestSession();
        var sharedProviders=new ProviderStore(Path.Combine(t.Root,"shared-providers"),[]);
        var initialBundled=change!="legacy-non-bundled";
        var initial=t.App with {Providers=sharedProviders,BundledWorkbench=initialBundled};
        await Reopen(t,initial);
        void Provider(object input)=>t.Call("provider",input,true);
        void Save(Endpoint endpoint)=>Provider(new {action="save",route="one",profile=new {kind="openai-compatible",
            baseURL=endpoint.Base+"v1",models=new object[]{new {id="m",reasoningEfforts=new[]{"low","high"},defaultReasoningEffort="low"}}}});
        void Group(params string[] ids)=>Provider(new {action="group",group=new {id="g1",name="日常",strategy="order",effort="high",
            sources=ids.Select(provider=>new {provider,model="m"})}});
        void Night(string provider)=>Provider(new {action="group",group=new {id="g2",name="夜间",
            sources=new[]{new {provider,model="m"}}}});
        Save(one);
        Provider(new {action="save",route="two",profile=new {kind="openai-compatible",baseURL=two.Base+"v1",
            models=new object[]{new {id="m",reasoningEfforts=new[]{"low","high"},defaultReasoningEffort="low"}}}});
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        if (change=="group") Group("one");
        if (change=="hours")
        {
            Night("one");
            Provider(new {action="group",group=new {id="g1",name="日常",sources=new[]{new {provider="one",model="m"}},
                hours=new[]{new {from=0,to=1,days=new[]{0},group="g2"}}}});
        }
        t.Route(change is "group" or "hours" ? "group:g1" : "one/m",[],true);
        await Reopen(t,initial);
        switch (change)
        {
            case "revoke": t.Call("revoke",new {session=t.Id},true); break;
            case "archive":
                foreach (var action in new[]{"archive","restore"}) t.Call("organize",new {session=t.Id,expected=t.Seq,action});
                break;
            case "suspend":
                foreach (var enabled in new[]{false,true}) Provider(new {action="suspend",route="one",enabled});
                break;
            case "key":
                Provider(new {action="key",route="one",secret=Wire.Id()});
                Provider(new {action="clearKey",route="one"});
                break;
            case "address": Save(two); Save(one); break;
            case "group": Group("one","two"); Group("one"); break;
            case "hours": Night("two"); Night("one"); break;
        }
        var upgraded=change=="unverified-package"
            ? initial with {BundledWorkbench=false}
            : initial with {Identity="ai.longe.workbench@upgraded",Generation=initial.Generation+1,
                PackageHash="upgraded-hash",Owners=[initial.Identity],BundledWorkbench=true};
        await Reopen(t,upgraded);
        Assert.False(t.Snapshot().GetProperty("authorized").GetBoolean());
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Send("blocked")).Code);
        Assert.Equal("blocked",t.Snapshot().GetProperty("draft").GetString());
        Assert.Empty(one.Seen);
        Assert.Empty(two.Seen);
        if (change=="legacy-non-bundled")
        {
            // One re-selection under BundledWorkbench=true writes the bundled receipt, surviving later upgrades.
            t.Route("one/m",[],true);
            await Reopen(t,upgraded with {Identity="ai.longe.workbench@later",Generation=upgraded.Generation+1,
                PackageHash="later-hash",Owners=[initial.Identity,upgraded.Identity],BundledWorkbench=true});
            Assert.True(t.Snapshot().GetProperty("authorized").GetBoolean());
            Assert.Equal("blocked",t.Snapshot().GetProperty("draft").GetString());
        }
    }

    [Fact]
    public async Task AGroupMovesToItsNextSourceAndRecordsWhereEachRequestWent()
    {
        await using var one=new Endpoint("来自甲") {Status=429};
        await using var two=new Endpoint("来自乙");
        await using var t=await Desk(one,two);
        t.Route("group:g1",[],true);
        t.Send("你好");
        var done=(await t.Wait()).GetRawText();
        Assert.Contains("来自乙",done);
        Assert.Contains("SOURCE_SWITCH",done);
        Assert.Single(one.Seen);
        Assert.Contains("\"reasoning_effort\":\"high\"",Assert.Single(two.Seen));
        var sent=t.Snapshot().GetProperty("history").EnumerateArray().Select(e=>e.GetProperty("item"))
            .Where(i=>i.GetProperty("kind").GetString()=="modelIntent").Select(i=>i.GetProperty("model").GetString());
        Assert.Equal(["one/m","two/m"],sent);
        Assert.Equal("group:g1",t.Snapshot().GetProperty("model").GetString());

        // The refused source rests, so the next task goes straight to the second one.
        t.Send("再来");
        await t.Wait();
        Assert.Single(one.Seen);
        var trace=t.Call("providers",new {},true).GetProperty("groups")[0].GetProperty("preview").GetProperty("trace");
        Assert.Equal("limited",trace[0].GetProperty("why").GetString());
    }

    // D-35, D-36. Choosing a route must not silently take the project tools or the access mode away.
    [Fact]
    public async Task AGroupKeepsTheAccessModeAndProjectToolsOfABoundConversation()
    {
        await using var one=new Endpoint("来自甲") {Status=429};
        await using var two=new Endpoint("来自乙");
        await using var t=await Desk(one,two);
        var folder=Directory.CreateDirectory(Path.Combine(t.Root,"work")).FullName;
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Call("project",new {session=t.Id,expected=t.Seq,root=folder},true);
        t.Route("group:g1",[],true);
        Assert.Equal("ask",t.Snapshot().GetProperty("access").GetString());
        t.Send("看看项目");
        await t.Wait();
        foreach (var name in new[]{"run_command","write_file","update_todos"})
        {
            Assert.Contains(name,Assert.Single(one.Seen));
            Assert.Contains(name,Assert.Single(two.Seen));
        }
    }

    [Fact]
    public async Task WithoutAutomaticSwitchingAGroupStaysAndOneWithNoSourceIsRefused()
    {
        await using var one=new Endpoint("甲") {Status=429};
        await using var two=new Endpoint("乙");
        await using var t=await Desk(one,two);
        t.Call("provider",new {action="save",route="one",profile=new {kind="openai-compatible",baseURL=one.Base+"v1",
            retryPolicy=new {mode="normal",maxRetries=1},
            models=new object[]{new {id="m",reasoningEfforts=new[]{"low","high"},defaultReasoningEffort="low"}}}},true);
        t.Call("provider",new {action="group",group=new {id="g1",name="日常",strategy="order",autoSwitch=false,
            sources=new[]{new {provider="one",model="m"},new {provider="two",model="m"}}}},true);
        t.Route("group:g1",[],true);
        t.Send("你好");
        Assert.Contains("RATE_LIMIT",(await t.Wait()).GetRawText());
        Assert.Equal(2,one.Seen.Count);
        Assert.Empty(two.Seen);
        t.Call("provider",new {action="suspend",route="one",enabled=false},true);
        t.Call("provider",new {action="suspend",route="two",enabled=false},true);
        Assert.Equal("NO_SOURCE",Assert.Throws<DeskError>(()=>t.Route("group:g1",[],true)).Code);
        // Draft stays intact when submission is refused with no available sources.
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Send("草稿不能丢")).Code);
        Assert.Equal("草稿不能丢",t.Snapshot().GetProperty("draft").GetString());
    }

    [Fact]
    public async Task ANewDestinationInAGroupNeedsANewChoice()
    {
        await using var one=new Endpoint("甲");
        await using var two=new Endpoint("乙");
        await using var t=await Desk(one,two);
        void Save(string name,params string[] providers)=>t.Call("provider",new {action="group",group=new {id="g1",name,
            sources=providers.Select(provider=>new {provider,model="m"})}},true);
        Save("日常","one");
        t.Route("group:g1",[],true);
        Save("改名","one");
        Assert.True(t.Snapshot().GetProperty("authorized").GetBoolean());
        Save("改名","one","two");
        Assert.False(t.Snapshot().GetProperty("authorized").GetBoolean());
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Send("不应静默发往新地址")).Code);
        Assert.Empty(two.Seen);
    }

    [Fact]
    public async Task EachConversationKeepsItsOwnModelAndNewOnesStartOnTheDefault()
    {
        await using var one=new Endpoint("甲");
        await using var two=new Endpoint("乙");
        await using var t=await Desk(one,two);
        void Choose(string session,string model,string? effort)=>t.Call("route",new {session,
            expected=t.Call("snapshot",new {session}).GetProperty("seq").GetInt64(),model,references=Array.Empty<long>(),
            external=true,setReasoningEffort=true,reasoningEffort=effort},true);
        Choose(t.Id,"one/m","high");
        var next=Wire.Id();
        t.Call("create",new {session=next});
        var fresh=t.Call("snapshot",new {session=next});
        Assert.Equal("one/m",fresh.GetProperty("model").GetString());
        Assert.True(fresh.GetProperty("authorized").GetBoolean());
        Assert.Equal("high",fresh.GetProperty("naming").GetProperty("effort").GetString());
        Choose(next,"two/m",null);
        Assert.Equal("one/m",t.Snapshot().GetProperty("model").GetString());
        Assert.Equal("high",t.Snapshot().GetProperty("naming").GetProperty("effort").GetString());

        // Changing only the level is not a hand-over: what was confirmed before stays.
        var revision=t.Snapshot().GetProperty("revision").GetString();
        Choose(t.Id,"one/m","low");
        Assert.Equal(revision,t.Snapshot().GetProperty("revision").GetString());
        t.Send("你好");
        await t.Wait();
        Assert.Contains("\"reasoning_effort\":\"low\"",Assert.Single(one.Seen));

        // D-66: hiding is only presentational. The current row stays, explicit naming and the default still work.
        t.Call("provider",new {action="visibility",route="one",models=Array.Empty<string>()},true);
        var hiddenRow=t.Call("handoff",new {session=t.Id},true).GetProperty("models").EnumerateArray()
            .Single(m=>m.GetProperty("id").GetString()=="one/m");
        Assert.True(hiddenRow.GetProperty("hidden").GetBoolean());
        t.Send("继续");
        await t.Wait();
        Assert.Equal(2,one.Seen.Count);
        Choose(next,"one/m","low");
        var brandNew=Wire.Id();
        t.Call("create",new {session=brandNew});
        Assert.Equal("one/m",t.Call("snapshot",new {session=brandNew}).GetProperty("model").GetString());
    }

    [Fact]
    public async Task DisabledSourcesCannotStartNewRoutesButKeepTheirExistingSession()
    {
        await using var one=new Endpoint("来自甲");
        await using var two=new Endpoint("来自乙");
        await using var t=await Desk(one,two);
        t.Route("one/m",[],true);
        t.Call("provider",new {action="disable",route="one",model="m",enabled=false},true);
        var current=t.Call("handoff",new {session=t.Id},true).GetProperty("models").EnumerateArray()
            .Single(m=>m.GetProperty("id").GetString()=="one/m");
        Assert.True(current.GetProperty("disabled").GetBoolean());
        t.Send("当前会话继续");
        await t.Wait();
        Assert.Single(one.Seen);

        var other=Wire.Id();
        t.Call("create",new {session=other});
        var expected=t.Call("snapshot",new {session=other}).GetProperty("seq").GetInt64();
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Call("route",new {session=other,expected,
            model="one/m",references=Array.Empty<long>(),external=true},true)).Code);

        // The group skips the disabled source for a new task and uses the remaining visible or hidden source.
        t.Call("provider",new {action="visibility",route="two",models=Array.Empty<string>()},true);
        t.Route("group:g1",[],true);
        t.Send("新任务换来源");
        var done=await t.Wait();
        Assert.Contains("来自乙",done.GetRawText());
        Assert.Single(one.Seen);
        Assert.Single(two.Seen);
        // D-66: subsequent tasks still prefer enabled sources over disabled ones.
        t.Send("第二次仍用未停用来源");
        var secondTask=await t.Wait();
        Assert.Contains("来自乙",secondTask.GetRawText());
        Assert.Single(one.Seen);
        Assert.Equal(2,two.Seen.Count);
        t.Call("provider",new {action="disable",route="two",model="m",enabled=false},true);
        // If every active source is later disabled, the already-bound session keeps its last source; another session cannot select it now.
        t.Send("已有路由继续");
        var resumed=await t.Wait();
        Assert.Contains("来自乙",resumed.GetRawText());
        Assert.Single(one.Seen);
        Assert.Equal(3,two.Seen.Count);
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Call("route",new {session=other,expected,
            model="group:g1",references=Array.Empty<long>(),external=true},true)).Code);
    }

    [Fact]
    public async Task R12_ALaterTaskFailsOverPastATurnedOffSource()
    {
        await using var one=new Endpoint("来自甲");
        await using var two=new Endpoint("来自乙");
        await using var three=new Endpoint("来自丙");
        await using var t=await Desk(one,two);
        t.Call("provider",new {action="save",route="three",profile=new {kind="openai-compatible",baseURL=three.Base+"v1",
            models=new object[]{new {id="m",reasoningEfforts=new[]{"low","high"},defaultReasoningEffort="low"}}}},true);
        t.Call("provider",new {action="group",group=new {id="g1",name="日常",strategy="order",
            sources=new[]{new {provider="one",model="m"},new {provider="two",model="m"},new {provider="three",model="m"}}}},true);
        t.Call("provider",new {action="disable",route="two",model="m",enabled=false},true);
        t.Route("group:g1",[],true);
        t.Send("第一次");
        await t.Wait();
        one.Status=429;
        t.Send("第二次");
        var done=await t.Wait();
        Assert.Empty(two.Seen);
        Assert.Contains("来自丙",done.GetRawText());
    }

    [Fact]
    public async Task FailoverNeverRoutesToDisabledSource()
    {
        await using var one=new Endpoint("来自甲") {Status=401};
        await using var two=new Endpoint("来自乙");
        await using var t=await Desk(one,two);
        t.Call("provider",new {action="disable",route="two",model="m",enabled=false},true);
        t.Route("group:g1",[],true);
        t.Send("拒答不换到已停用来源");
        var done=await t.Wait();
        Assert.DoesNotContain("来自乙",done.GetRawText());
        Assert.Single(one.Seen);
        Assert.Empty(two.Seen);
    }

    [Fact]
    public async Task VisibilityUpdatesPreserveDisabledModelOverridesAndEmptyGroupIsNotMarkedDisabled()
    {
        await using var one=new Endpoint("甲");
        await using var two=new Endpoint("乙");
        await using var t=await Desk(one,two);
        t.Call("provider",new {action="save",route="one",profile=new {kind="openai-compatible",baseURL=one.Base+"v1",
            models=new object[]{new {id="a"},new {id="b"},new {id="c",defaultEnabled=false}}}},true);
        t.Call("provider",new {action="visibility",route="one",models=new[]{"a","b","c"}},true);
        t.Call("provider",new {action="disable",route="one",model="b",enabled=false},true);
        t.Call("provider",new {action="disable",route="one",model="c",enabled=false},true);
        // Hide only the active model "a"; disabled models "b" (default visible) and "c" (explicit visible override) keep their visibility.
        t.Call("provider",new {action="visibility",route="one",models=Array.Empty<string>()},true);
        t.Call("provider",new {action="enableAll",route="one"},true);
        var models=t.Call("providers",new {},true).GetProperty("providers").EnumerateArray()
            .First(p=>p.GetProperty("route").GetString()=="one").GetProperty("models").EnumerateArray()
            .ToDictionary(m=>m.GetProperty("model").GetString()!,m=>m.GetProperty("visible").GetBoolean());
        Assert.False(models["a"]);
        Assert.True(models["b"]);
        Assert.True(models["c"]);

        // An empty smart route has no sources, not disabled sources.
        t.Call("provider",new {action="group",group=new {id="empty",name="空路由",sources=Array.Empty<object>()}},true);
        var emptyRoute=t.Call("handoff",new {session=t.Id},true).GetProperty("models").EnumerateArray()
            .Single(m=>m.GetProperty("id").GetString()=="group:empty");
        Assert.False(emptyRoute.GetProperty("disabled").GetBoolean());
    }

    [Fact]
    public async Task DefaultGroupAlsoSkipsDisabledSourcesOnItsFirstTask()
    {
        await using var one=new Endpoint("来自甲");
        await using var two=new Endpoint("来自乙");
        await using var t=await Desk(one,two);
        t.Call("provider",new {action="disable",route="one",model="m",enabled=false},true);
        t.Route("group:g1",[],true);
        var fresh=Wire.Id();
        t.Id=fresh;
        t.Call("create",new {session=fresh});
        t.Send("默认路由的首个任务");
        var done=await t.Wait();
        Assert.Contains("来自乙",done.GetRawText());
        Assert.Empty(one.Seen);
        Assert.Single(two.Seen);
    }

    [Fact]
    public async Task MidStreamAbortDoesNotFailOverToNextSource()
    {
        await using var one=new Endpoint("甲") {AbortMidStream=true};
        await using var two=new Endpoint("乙");
        await using var t=await Desk(one,two);
        t.Route("group:g1",[],true);
        t.Send("半截中断");
        var done=(await t.Wait()).GetRawText();
        Assert.DoesNotContain("SOURCE_SWITCH",done);
        Assert.DoesNotContain("乙",done);
        Assert.Empty(two.Seen);
    }

    [Fact]
    public async Task CreateReplayDoesNotOverwriteExistingSessionOrGrantExternal()
    {
        await using var one=new Endpoint("甲");
        await using var two=new Endpoint("乙");
        await using var t=await Desk(one,two);
        var session=Wire.Id();
        t.Call("create",new {session});
        t.Call("route",new {session,expected=t.Call("snapshot",new {session}).GetProperty("seq").GetInt64(),
            model="one/m",references=Array.Empty<long>(),external=true},true);
        t.Call("provider",new {action="save",route="one",profile=new {kind="openai-compatible",baseURL=one.Base+"v1",
            displayName="已改地址",models=new object[]{new {id="m"}}}},true);
        Assert.False(t.Call("snapshot",new {session}).GetProperty("authorized").GetBoolean());
        // Untrusted create replay on an existing non-tutorial session must not re-run Begin() or re-authorize external send.
        t.Call("create",new {session});
        var snap=t.Call("snapshot",new {session});
        Assert.False(snap.GetProperty("authorized").GetBoolean());
        Assert.Equal("one/m",snap.GetProperty("model").GetString());
    }

    [Fact]
    public async Task RemovingProviderOrGroupRevokesGrantsAndCleansGroupSources()
    {
        await using var one=new Endpoint("甲");
        await using var two=new Endpoint("乙");
        await using var t=await Desk(one,two);
        t.Route("group:g1",[],true);
        Assert.True(t.Snapshot().GetProperty("authorized").GetBoolean());
        // Removing a provider strips its sources from groups and revokes group grants.
        t.Call("provider",new {action="remove",route="one"},true);
        Assert.False(t.Snapshot().GetProperty("authorized").GetBoolean());
        var sources=t.Call("providers",new {},true).GetProperty("groups")[0].GetProperty("sources").EnumerateArray().ToArray();
        Assert.Single(sources);
        Assert.Equal("two",sources[0].GetProperty("provider").GetString());
        // Re-authorizing and then removing the group withdraws grants; recreating the same id requires a new choice.
        t.Route("group:g1",[],true);
        Assert.True(t.Snapshot().GetProperty("authorized").GetBoolean());
        t.Call("provider",new {action="removeGroup",id="g1"},true);
        Assert.False(t.Snapshot().GetProperty("authorized").GetBoolean());
        t.Call("provider",new {action="group",group=new {id="g1",name="重建",sources=new[]{new {provider="two",model="m"}}}},true);
        Assert.False(t.Snapshot().GetProperty("authorized").GetBoolean());
    }

    [Fact]
    public async Task ReAddingPreviouslyHiddenCustomModelRestoresItVisible()
    {
        await using var one=new Endpoint("甲");
        await using var two=new Endpoint("乙");
        await using var t=await Desk(one,two);
        t.Call("provider",new {action="visibility",route="one",models=Array.Empty<string>()},true);
        t.Call("provider",new {action="models",route="one",models=Array.Empty<string>()},true);
        t.Call("provider",new {action="models",route="one",models=new[]{"m"}},true);
        var provider=t.Call("providers",new {},true).GetProperty("providers").EnumerateArray()
            .First(p=>p.GetProperty("route").GetString()=="one");
        Assert.True(provider.GetProperty("models")[0].GetProperty("visible").GetBoolean());
    }

    [Fact]
    public async Task LegacyRecommendedFieldIsAcceptedWithoutEmittingRecommendations()
    {
        await using var endpoint=new Endpoint("ok");
        await using var t=await Desk(endpoint,endpoint);
        t.Call("provider",new {action="save",route="legacy",profile=new {kind="openai-compatible",baseURL=endpoint.Base+"v1",
            models=new object[]{new {id="m1",recommended=true},new {id="m2"}}}},true);
        var provider=t.Call("providers",new {},true).GetProperty("providers").EnumerateArray()
            .First(p=>p.GetProperty("route").GetString()=="legacy");
        var catalogModels=provider.GetProperty("models").EnumerateArray().ToArray();
        Assert.Equal(["m1","m2"],catalogModels.Select(m=>m.GetProperty("model").GetString()!).ToArray());
        Assert.All(catalogModels,m=>Assert.False(m.TryGetProperty("recommended",out _)));
        var handoff=t.Call("handoff",new {session=t.Id},true);
        var legacyModels=handoff.GetProperty("models").EnumerateArray()
            .Where(m=>m.GetProperty("provider").GetString()=="legacy").ToArray();
        Assert.Equal(2,legacyModels.Length);
        Assert.All(legacyModels,m=>Assert.False(m.TryGetProperty("recommended",out _)));
    }
}
