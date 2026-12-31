using System.Text.Json;
using Longe.Agent;
using static Longe.Agent.Tests.LoopbackGo;
namespace Longe.Agent.Tests;
// Regressions around model routing, provider streams and usage: what a service or the owner may do midway
// must neither lose a good reply nor drop a pause the service asked for.
public sealed class RouteAndStreamRecoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("longe-recovery-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private DeskBinding Binding() => new("ai.longe.workbench@test",_root,1,new string('b',64),["sessions@1","agent@1","models@1"],"",
        (a,_)=>{a();return Task.CompletedTask;});
    private static JsonElement J(object v)=>JsonSerializer.SerializeToElement(v,TestWire.Json);
    private sealed class Clock:TimeProvider { DateTimeOffset n=new(2026,12,16,10,0,0,TimeSpan.Zero); public override DateTimeOffset GetUtcNow()=>n; public void Advance(TimeSpan d)=>n+=d; }
    private ProviderHub Hub(params string[] routes)
    {
        var hub=new ProviderHub(Binding(),_=>new FixtureSecret(),new Clock());
        foreach (var r in routes) hub.Update(J(new{action="save",route=r,profile=new{kind="openai-compatible",baseURL="http://127.0.0.1:9/v1",models=new object[]{new{id="m"}}}}));
        hub.Update(J(new{action="group",group=new{id="g1",name="g",strategy="order",sources=routes.Select(r=>new{provider=r,model="m"})}}));
        return hub;
    }
    private static Turn T()=>new("s","j","1/1/x",Stage.Answer,"q",[new("system","s"),new("user","u")],[],null,[]);

    // D-108. Private output spends tokens even when the user saw no text.
    [Theory]
    [InlineData("", true)]
    [InlineData("{\"reasoning_content\":\"thinking\"}", false)]
    [InlineData("{\"tool_calls\":[{\"index\":0,\"id\":\"c1\"}]}", false)]
    public async Task QuotaMovesOnlyBeforeGeneration(string delta, bool movable)
    {
        await using var hub=Hub("one","two");
        var task=hub.Start((GroupModel)hub.Find("group:g1")!,null,10);
        var prefix=delta.Length==0 ? "" : "data: {\"choices\":[{\"index\":0,\"delta\":"+delta+"}]}\n\n";
        await using var body=new MemoryStream(Wire.Utf8.GetBytes(prefix+"data: {\"error\":{\"code\":\"insufficient_quota\"}}\n\n"));
        var error=await Assert.ThrowsAsync<ModelError>(()=>ChatCompletionsWire.ReadAsync(body,_=>{},default));
        Assert.Equal("QUOTA",error.Code);
        Assert.Equal(movable,task.Advance(error,T()));
    }

    [Fact] public async Task R12_AGroupTriesAgainAfterASourceComesBack()
    {
        await using var hub=Hub("one","two");
        var task=hub.Start((GroupModel)hub.Find("group:g1")!,null,10);
        Assert.Equal("one/m",task.Current.Id);
        hub.Update(J(new{action="suspend",route="two",enabled=false}));
        Assert.False(task.Advance(new ModelError("RATE_LIMIT",true),T()));
        hub.Update(J(new{action="suspend",route="two",enabled=true}));
        Assert.True(task.Advance(new ModelError("RATE_LIMIT",true),T()));
    }
    [Fact] public async Task R12_FailoverSkipsASourceTheOwnerTurnedOff()
    {
        await using var hub=Hub("one","two","three");
        hub.Update(J(new{action="disable",route="two",model="m",enabled=false}));
        var task=hub.Start((GroupModel)hub.Find("group:g1",null,false)!,"one/m",10);
        Assert.True(task.Advance(new ModelError("RATE_LIMIT",true),T()));
        Assert.Equal("three/m",task.Current.Id);
    }
    [Fact] public async Task R12_FailoverNeverFallsBackToATurnedOffSource()
    {
        await using var hub=Hub("one","two");
        hub.Update(J(new{action="disable",route="two",model="m",enabled=false}));
        var task=hub.Start((GroupModel)hub.Find("group:g1",null,false)!,"one/m",10);
        Assert.False(task.Advance(new ModelError("RATE_LIMIT",true),T()));
    }
    [Fact] public async Task GoStream_AcceptsNumberedEvents()
    {
        const string m=GoClient.First;
        var f=Event(m,new{content="ok"})+Event(m,new{},"stop")+Final(m);
        int i=0;
        var numbered=System.Text.RegularExpressions.Regex.Replace(f,"data:",_=>"id: "+(++i)+"\ndata:");
        await using var b=new MemoryStream(Wire.Utf8.GetBytes(numbered));
        Assert.Equal("ok",(await GoStream.ReadAsync(b,m,_=>{},default)).Text);
    }
    [Fact] public async Task GoStream_AHalfLineIsTruncated()
    {
        const string m=GoClient.First;
        var f=Event(m,new{content="ok"})+"data: {\"id\":\"fra";
        await using var b=new MemoryStream(Wire.Utf8.GetBytes(f));
        Assert.Equal("TRUNCATED",(await Assert.ThrowsAsync<ModelError>(()=>GoStream.ReadAsync(b,m,_=>{},default))).Code);
    }
    private static async Task<Completion> Chat(string s){await using var b=new MemoryStream(Wire.Utf8.GetBytes(s));return await ChatCompletionsWire.ReadAsync(b,_=>{},default);}
    [Fact] public async Task ChatCompletions_FinishReasonOnEveryChunk()
    {
        string C(string t)=>"data: "+TestWire.Text(new{choices=new[]{new{index=0,delta=new{content=t},finish_reason="stop"}}})+"\n\n";
        Assert.Equal("你好",(await Chat(C("你")+C("好")+"data: [DONE]\n\n")).Text);
    }
    [Fact] public async Task ChatCompletions_EmptyFragmentsAfterFinish()
    {
        var s="data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"a\",\"function\":{\"name\":\"read_file\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n"+
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"\",\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\"}}]}}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2}}\n\ndata: [DONE]\n\n";
        Assert.Single((await Chat(s)).Calls);
    }
    private static async Task<Completion> Msg(params string[] s){await using var b=new MemoryStream(Wire.Utf8.GetBytes(string.Concat(s.Select(x=>"data: "+x+"\n\n"))));return await AnthropicMessagesWire.ReadAsync(b,_=>{},default);}
    const string Start="{\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5}}}",Block="{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}",
        Delta="{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"hi\"}}",Stop="{\"type\":\"content_block_stop\",\"index\":0}",
        MD="{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":3}}",MS="{\"type\":\"message_stop\"}";
    [Fact] public async Task Messages_BlockStopAfterMessageDelta()=>Assert.Equal("hi",(await Msg(Start,Block,Delta,MD,Stop,MS)).Text);
    [Fact] public async Task Messages_RepeatedBlockStop()=>Assert.Equal("hi",(await Msg(Start,Block,Delta,Stop,Stop,MD,MS)).Text);
    [Fact] public async Task Messages_BlockStopWithoutIndex()=>Assert.Equal("hi",(await Msg(Start,Block,Delta,"{\"type\":\"content_block_stop\"}",MD,MS)).Text);
    [Fact] public async Task Messages_ServerToolInputIsSkipped()=>Assert.Equal("hi",(await Msg(Start,"{\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"server_tool_use\",\"id\":\"s\",\"name\":\"web_search\",\"input\":{}}}",
        "{\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{}\"}}","{\"type\":\"content_block_stop\",\"index\":1}",Block,Delta,Stop,MD,MS)).Text);

    private sealed class Prov:IUsageProvider
    {
        public Func<ValueTask<UsageReading>>? H; public int N;
        public UsageProviderDefinition Definition{get;}=new("test","T","T",[new("token","T","H")],"https://example.test/usage");
        public ValueTask<UsageReading> FetchAsync(UsageAccount a,IReadOnlyDictionary<string,string> c,CancellationToken t=default){Interlocked.Increment(ref N);return H!();}
    }
    private sealed class Cat(IUsageProvider p):IUsageProviderCatalog{public IReadOnlyList<IUsageProvider> Providers{get;}=[p];}
    [Fact] public async Task Usage_RenamingDuringARefusalKeepsThePause()
    {
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var p=new Prov();p.H=async()=>{entered.TrySetResult();await gate.Task;throw new UsageException("rate-limited","429",TimeSpan.FromSeconds(600));};
        var clock=new Clock();var secret=new FixtureSecret();
        await using var s=new UsageService(Binding(),null,_=>secret,new Cat(p),timeProvider:clock);
        var a=await s.SaveAsync(new("test","a",Credentials:new Dictionary<string,string>{["token"]="x"}));
        var r=s.RefreshAsync(a.Id).AsTask();await entered.Task;
        await s.SaveAsync(new("test","b"),a.Id,a.Revision);
        gate.SetResult();await r;
        clock.Advance(TimeSpan.FromSeconds(20));
        await s.RefreshAsync(a.Id);
        Assert.Equal(1,p.N);
    }
    [Fact] public async Task Go_AReplacedKeyDropsTheApprovalEvenIfSavingFails()
    {
        await using var server=new LoopbackGo();
        await using var t=new TestSession();
        var secret=new FixtureSecret();
        await t.Desk.DisposeAsync();
        var client=new GoClient(t.App,secret,server.Endpoint);
        t.Desk=new AgentDesk(t.App,[new PracticeModel(),..client.Models()],connections:client);
        t.Call("credential",new{action="save",secret=server.Expected},true);
        t.Call("credential",new{action="check",session=t.Id,plan="go",balanceOff=true},true);
        while (t.Call("connection",new{},true).GetProperty("status").GetString()=="checking") await Task.Delay(5);
        t.Call("credential",new{action="arm",session=t.Id,plan="go",balanceOff=true,confirmed=true,cap=.5m,model=GoClient.First,stage="normal",rechecked=true},true);
        Assert.Equal(GoClient.First,t.Call("connection",new{},true).GetProperty("armed").GetString());
        // The marker cannot be replaced: a directory stands in its place.
        var marker=Directory.GetFiles(t.Root,"configured.json",SearchOption.AllDirectories).Single();
        File.Delete(marker);Directory.CreateDirectory(marker);
        Assert.ThrowsAny<Exception>(()=>t.Call("credential",new{action="save",secret="other-account-key"},true));
        Assert.Equal("other-account-key",System.Text.Encoding.UTF8.GetString(secret.Resolve()));
        var after=t.Call("connection",new{},true);
        Assert.Equal(JsonValueKind.Null,after.TryGetProperty("armed",out var armed) ? armed.ValueKind : JsonValueKind.Null);
        Directory.Delete(marker);
    }
    [Fact] public async Task Usage_ResavingTheRouteKeepsThePause()
    {
        var clock=new Clock();var p=new Prov();
        p.H=()=>throw new UsageException("rate-limited","429",TimeSpan.FromSeconds(600));
        var def=new DeepSeekProvider(p);
        var sec=new Dictionary<string,FixtureSecret>();
        await using var hub=new ProviderHub(Binding(),r=>{lock(sec) return sec.TryGetValue(r,out var x)?x:sec[r]=new();},clock);
        hub.Update(J(new{action="save",route="deepseek",profile=new{displayName="a",api="openai-completions",baseUrl="https://api.deepseek.com/v1"}}));
        hub.Update(J(new{action="key",route="deepseek",secret="k"}));
        await using var s=new UsageService(Binding(),hub,_=>new FixtureSecret(),new Cat(def),timeProvider:clock);
        await s.RefreshAsync("link:deepseek");
        Assert.Equal(1,p.N);
        hub.Update(J(new{action="save",route="deepseek",profile=new{displayName="renamed",api="openai-completions",baseUrl="https://api.deepseek.com/v1"}}));
        await s.RefreshAsync("link:deepseek");
        Assert.Equal(1,p.N);
    }
    private sealed class DeepSeekProvider(Prov p):IUsageProvider
    {
        readonly IUsageProvider real=new UsageProviderCatalog(new HttpClient()).Providers.Single(x=>x.Definition.Id=="deepseek");
        public UsageProviderDefinition Definition=>real.Definition;
        public ValueTask<UsageReading> FetchAsync(UsageAccount a,IReadOnlyDictionary<string,string> c,CancellationToken t=default)=>p.FetchAsync(a,c,t);
    }
}
