using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// S-48, R-10, R-23. Shell completion has its own consent and sends one line only.
public sealed class ShellCompletionTests
{
    private static async Task<(TestSession Session,ConcurrentDictionary<string,FixtureSecret> Secrets)> Start(Uri server)
    {
        var t=new TestSession();
        var secrets=new ConcurrentDictionary<string,FixtureSecret>();
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],
            directory:new ProviderHub(t.App,route=>secrets.GetOrAdd(route,_=>new FixtureSecret())));
        t.Call("provider",new {action="save",route="acme",profile=new {kind="openai-compatible",baseURL=server+"v1",
            models=new object[]{new {id="m1",reasoningEfforts=new[]{"low","high"}}}}},true);
        return (t,secrets);
    }

    // S-48. The same profile opened by the next Host process.
    private static async Task Restart(TestSession t,ConcurrentDictionary<string,FixtureSecret> secrets,DeskBinding? app=null)
    {
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(app ?? t.App,[new PracticeModel()],
            directory:new ProviderHub(app ?? t.App,route=>secrets.GetOrAdd(route,_=>new FixtureSecret())));
    }
    private static string Record(TestSession t)=>Path.Combine(t.Store,"connection","shell-completion.json");
    private static void SaveProvider(TestSession t,string address)=>t.Call("provider",new {action="save",route="acme",
        profile=new {kind="openai-compatible",baseURL=address,models=new object[]{new {id="m1"},new {id="m2"}}}},true);

    [Fact]
    public async Task S48_AConsentSurvivesARestartWithoutKeepingLinesOrKeys()
    {
        await using var endpoint=new ProviderTests.Endpoint();
        var (t,secrets)=await Start(endpoint.Base);
        await using var owned=t;
        t.Call("provider",new {action="key",route="acme",secret="local-only-key"},true);
        var old=Enable(t);
        await t.Desk.SuggestAsync(old,"git st",default);
        var kept=File.ReadAllText(Record(t));
        Assert.DoesNotContain("git st",kept);
        Assert.DoesNotContain("local-only-key",kept);
        // D-35. The offered list of models is not where requests go.
        t.Call("provider",new {action="models",route="acme",models=new[]{"m1","m2"}},true);
        await Restart(t,secrets);
        Assert.Single(endpoint.Seen);
        var state=t.Call("suggest",new {action="state"},true);
        Assert.True(state.GetProperty("enabled").GetBoolean());
        Assert.Contains(endpoint.Base.ToString(),state.GetProperty("destination").GetString());
        await Assert.ThrowsAsync<DeskError>(()=>t.Desk.SuggestAsync(old,"git st",default));
        Assert.Equal("来自提供方",await t.Desk.SuggestAsync(state.GetProperty("grant").GetString()!,"git st",default));
        Assert.Equal(2,endpoint.Seen.Count);
    }

    [Theory]
    [InlineData("off",false)]
    [InlineData("key",false)]
    [InlineData("clearKey",false)]
    [InlineData("address",false)]
    [InlineData("suspend",false)]
    [InlineData("model",false)]
    [InlineData("remove",false)]
    [InlineData("generation",true)]
    [InlineData("package",true)]
    [InlineData("owner",true)]
    [InlineData("damaged",true)]
    [InlineData("forged",true)]
    public async Task S48_AChangeEndsTheConsentForTheNextRunToo(string change,bool lapsed)
    {
        await using var endpoint=new ProviderTests.Endpoint();
        var (t,secrets)=await Start(endpoint.Base);
        await using var owned=t;
        Enable(t);
        var app=t.App;
        switch (change)
        {
            case "off": t.Call("suggest",new {action="disable"},true); break;
            case "key": t.Call("provider",new {action="key",route="acme",secret="another-key"},true); break;
            case "clearKey": t.Call("provider",new {action="clearKey",route="acme"},true); break;
            case "address":
                // Changed and changed back is still a change.
                SaveProvider(t,"http://127.0.0.1:9/v1");
                SaveProvider(t,endpoint.Base+"v1");
                break;
            case "suspend":
                t.Call("provider",new {action="suspend",route="acme",enabled=false},true);
                t.Call("provider",new {action="suspend",route="acme",enabled=true},true);
                break;
            case "model":
                t.Call("provider",new {action="models",route="acme",models=new[]{"m2"}},true);
                t.Call("provider",new {action="models",route="acme",models=new[]{"m1","m2"}},true);
                break;
            case "remove":
                t.Call("provider",new {action="remove",route="acme"},true);
                SaveProvider(t,endpoint.Base+"v1");
                break;
            case "generation": app=app with {Generation=2}; break;
            case "package": app=app with {PackageHash="another"}; break;
            case "owner": app=app with {Identity="another@owner"}; break;
            case "damaged": File.WriteAllText(Record(t),"{"); break;
            case "forged": File.WriteAllText(Record(t),File.ReadAllText(Record(t)).Replace("127.0.0.1","127.0.0.2")); break;
        }
        await Restart(t,secrets,app);
        var state=t.Call("suggest",new {action="state"},true);
        Assert.False(state.GetProperty("enabled").GetBoolean());
        // Only a consent the user did not end in view is explained.
        Assert.Equal(lapsed,state.TryGetProperty("issue",out var _));
        Assert.False(File.Exists(Record(t)));
        Assert.Empty(endpoint.Seen);
    }

    private static JsonElement Offer(TestSession t)=>
        t.Call("suggest",new {action="offer"},true).GetProperty("models").EnumerateArray().Single();
    private static string Enable(TestSession t)=>t.Call("suggest",new {action="enable",model="acme/m1",
        destination=Offer(t).GetProperty("destination").GetString()},true).GetProperty("grant").GetString()!;

    [Fact]
    public async Task S48_OnlyAConfirmedDestinationReceivesExactlyTheCurrentLine()
    {
        await using var endpoint=new ProviderTests.Endpoint();
        var (t,_)=await Start(endpoint.Base);
        await using var owned=t;
        Assert.False(t.Call("suggest",new {action="state"},true).GetProperty("enabled").GetBoolean());
        Assert.Equal("REVOKED",(await Assert.ThrowsAsync<DeskError>(()=>t.Desk.SuggestAsync("",
            "git st",default))).Code);
        // Neither a conversation's model nor a practice model turns this on.
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("suggest",new {action="enable",model="acme/m1",
            destination="somewhere else"},true)).Code);
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Call("suggest",new {action="enable",
            model=new PracticeModel().Profile.Id,destination=""},true)).Code);
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("suggest",new {action="offer"})).Code);
        Assert.Empty(endpoint.Seen);

        var grant=Enable(t);
        Assert.Equal("来自提供方",await t.Desk.SuggestAsync(grant,"git st",default));
        var sent=Assert.Single(endpoint.Seen);
        using var body=JsonDocument.Parse(sent.Body);
        var message=Assert.Single(body.RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal(ShellContinuation.Prompt("git st"),message.GetProperty("content").GetString());
        Assert.Equal(48,body.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(body.RootElement.TryGetProperty("tools",out var _));
        Assert.False(body.RootElement.TryGetProperty("reasoning_effort",out var _));
        Assert.DoesNotContain(t.Root,sent.Body);
        Assert.Empty(t.Notes("route"));

        // Never sent: an empty line, a control character or an overlong line.
        foreach (var line in new[]{""," ","a\tb",new string('x',4001)})
            Assert.Null(await t.Desk.SuggestAsync(grant,line,default));
        t.Call("suggest",new {action="disable"},true);
        await Assert.ThrowsAsync<DeskError>(()=>t.Desk.SuggestAsync(grant,"git st",default));
        Assert.Single(endpoint.Seen);
    }

    [Theory]
    [InlineData("key")]
    [InlineData("edit")]
    [InlineData("remove-model")]
    [InlineData("suspend")]
    [InlineData("off")]
    public async Task S48_AChangeWhileWaitingVoidsTheReplyAndTheConsent(string change)
    {
        await using var endpoint=new ProviderTests.Endpoint(true);
        var (t,_)=await Start(endpoint.Base);
        await using var owned=t;
        var grant=Enable(t);
        var pending=t.Desk.SuggestAsync(grant,"git st",default);
        await endpoint.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (change=="key") t.Call("provider",new {action="key",route="acme",secret="local-only-key"},true);
        else if (change=="edit") t.Call("provider",new {action="save",route="acme",profile=new {kind="openai-compatible",
            baseURL=endpoint.Base+"v1",headers=new Dictionary<string,string> {["X-Edited"]="1"},
            models=new object[]{new {id="m1",reasoningEfforts=new[]{"low","high"}}}}},true);
        else if (change=="remove-model") t.Call("provider",new {action="models",route="acme",models=new[]{"m2"}},true);
        else if (change=="suspend") t.Call("provider",new {action="suspend",route="acme",enabled=false},true);
        else t.Call("suggest",new {action="disable"},true);
        endpoint.Hold.SetResult(true);
        Assert.Equal("REVOKED",(await Assert.ThrowsAsync<DeskError>(()=>pending)).Code);
        Assert.False(t.Call("suggest",new {action="state"},true).GetProperty("enabled").GetBoolean());
        await Assert.ThrowsAsync<DeskError>(()=>t.Desk.SuggestAsync(grant,"git sta",default));
        Assert.Single(endpoint.Seen);
    }

    // R-8. OpenCode Go refuses any inference without an id, and a shell line has no conversation.
    [Fact]
    public async Task S48_OpenCodeGoGetsOneIdPerConsent()
    {
        await using var endpoint=new ProviderTests.Endpoint {RequireSession=true};
        var (t,_)=await Start(endpoint.Base);
        await using var owned=t;
        t.Call("provider",new {action="remove",route="acme"},true);
        t.Call("provider",new {action="save",route="opencode-go",profile=new {baseURL=endpoint.Base+"v1",
            models=new object[]{new {id="m1"}}}},true);
        string On()=>t.Call("suggest",new {action="enable",model="opencode-go/m1",
            destination=Offer(t).GetProperty("destination").GetString()},true).GetProperty("grant").GetString()!;
        var grant=On();
        Assert.Equal("来自提供方",await t.Desk.SuggestAsync(grant,"git st",default));
        Assert.Equal("来自提供方",await t.Desk.SuggestAsync(grant,"git lo",default));
        t.Call("suggest",new {action="disable"},true);
        Assert.Equal("来自提供方",await t.Desk.SuggestAsync(On(),"git st",default));
        var sent=endpoint.Seen.Select(x=>x.Session!).ToArray();
        Assert.Equal(3,sent.Length);
        Assert.Equal(sent[0],sent[1]);
        Assert.NotEqual(sent[0],sent[2]);
        Assert.All(sent,id=>Assert.Matches("^[0-9a-f]{64}$",id));
        Assert.DoesNotContain(sent,id=>id.Contains(grant) || id.Contains(t.Id));
    }

    [Fact]
    public async Task S48_TheNextKeyCancelsTheOlderRequest()
    {
        await using var endpoint=new ProviderTests.Endpoint(true);
        var (t,_)=await Start(endpoint.Base);
        await using var owned=t;
        using var key=new CancellationTokenSource();
        var pending=t.Desk.SuggestAsync(Enable(t),"git st",key.Token);
        await endpoint.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await key.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>pending);
    }

    [Theory]
    [InlineData("git st","atus","atus")]
    [InlineData("git st","git status","atus")]
    [InlineData("git"," checkout main"," checkout main")]
    [InlineData("ls a","a",null)]
    [InlineData("cd ","\"src\"","src")]
    [InlineData("ls","\u001b[31m -la\u001b[0m"," -la")]
    [InlineData("ls"," -la\nrm -rf x"," -la")]
    [InlineData("ls","\u001b]0;title\u0007 -l<|eos|>"," -l")]
    [InlineData("ls","\n",null)]
    [InlineData("ls",null,null)]
    public void S48_AReplyIsReducedToTheTextAfterTheCursor(string line,string? reply,string? expected)=>
        Assert.Equal(expected,ShellContinuation.From(line,reply));
}
