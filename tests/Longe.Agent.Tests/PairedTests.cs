using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Agent;
using static Longe.Agent.Tests.LoopbackGo;

namespace Longe.Agent.Tests;

// W02/W12. Same inputs and observable facts as the real DSH driver in tests/workbench/reference.
// Exercise the actual desk, journal, consent and adapter boundaries. Never compare reply prose.
public sealed class PairedTests
{
    private static readonly JsonElement Samples=JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"paired.json")),TestWire.Json);

    public static IEnumerable<object[]> Cases()=>Samples.EnumerateObject().Select(row=>new object[]{row.Name});

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task SharedScenario(string key)
    {
        var row=Samples.GetProperty(key);
        var observed=await Run(key,row.GetProperty("input"));
        var actual=JsonSerializer.SerializeToNode(observed,TestWire.Json);
        var expected=JsonNode.Parse(row.GetProperty("facts").GetRawText());
        Assert.True(JsonNode.DeepEquals(expected,actual),$"{key} expected {expected} observed {actual}");
    }

    private sealed class Driver : IModel
    {
        public ModelProfile Profile { get; }=new("practice","scripted","local",false,262144,2048);
        internal readonly List<Turn> Requests=[];
        internal string[] Calls=[];
        internal Action<Turn>? Observe;

        public Task<Completion> BeginAsync(Turn turn,Action<string> display,CancellationToken token)
        {
            Requests.Add(turn);
            Observe?.Invoke(turn);
            if (turn.Stage==Stage.Propose)
                return Task.FromResult(new Completion("",[new("proposal",Contracts.Propose,
                    TestWire.Text(new Contracts.ProposalArgs(turn.Target!,"draft")))],new(1,1)));
            if (turn.Sources.Length!=0 && !turn.Messages.Any(l=>l.Role=="tool"))
            {
                var calls=Calls.Select((c,i)=>new ToolCall(c,Contracts.Read,TestWire.Text(
                    new Contracts.ReadArgs(turn.Sources[i].Id)))).ToArray();
                return Task.FromResult(new Completion("",calls,new(1,1)));
            }
            return Task.FromResult(new Completion("end",[],new(1,1)));
        }
    }

    private sealed class Chunks(byte[] data,int size) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> bytes,CancellationToken token=default)=>
            base.ReadAsync(bytes[..Math.Min(bytes.Length,size)],token);
    }

    private static async Task<object> Run(string key,JsonElement x)
    {
        string Value(string name)=>x.GetProperty(name).GetString()!;
        var driver=new Driver();
        await using var t=new TestSession([driver,new PracticeModel(true)]);
        switch (key)
        {
            case "A01":
            {
                Assert.Equal(Value("initial"),t.Snapshot().GetProperty("model").GetString());
                t.Route(Value("next"),[]);
                var first=t.Snapshot().GetProperty("model").GetString();
                t.Id=Wire.Id();
                t.Call("create",new CreateInput(t.Id,Tutorial:true));
                return new {first,second=t.Snapshot().GetProperty("model").GetString()};
            }
            case "A02":
            {
                Assert.Throws<DeskError>(()=>t.Send(Value("empty")));
                var emptyAccepted=t.Notes("accepted").Any();
                var prior=t.Send(Value("draft"));
                t.Save(Value("next"));
                t.Call("submit",prior);
                await t.Wait();
                return new {emptyAccepted,accepted=t.Notes("accepted").Count(),
                    nextPreserved=t.Snapshot().GetProperty("draft").GetString()==Value("next")};
            }
            case "A03": case "A05":
            {
                Assert.Equal(Contracts.Read,Value("tool"));
                driver.Calls=x.GetProperty("ids").EnumerateArray().Select(id=>id.GetString()!).ToArray();
                t.Grant(write:false);
                t.Send(Value("question"));
                await t.Wait();
                var output=driver.Requests.Last().Messages;
                var results=output.Where(x=>x.Role=="tool").Select(x=>x.Correlation).ToArray();
                if (key=="A05")
                    return new {calls=output.SelectMany(m=>m.Calls??[]).Select(c=>c.Id).ToArray(),results};
                return new {requests=driver.Requests.Count,tools=t.Notes("tool").Count(),
                    results=results.Length,final=t.Notes("answer").Count()};
            }
            case "A04":
            {
                Assert.False(x.GetProperty("open").GetBoolean());
                Assert.Equal(Contracts.Propose,Value("tool"));
                Assert.Throws<DeskError>(()=>t.Call("decide",new {session=t.Id,task=Wire.Id(),
                    decision=Wire.Id(),approve=true},true));
                Assert.False(File.Exists(t.FilePath));
                return new {accepted=t.Notes("review").Any(),decisions=t.Notes("approved").Count()};
            }
            case "A06":
            {
                driver.Calls=["read"];
                File.WriteAllText(Path.Combine(t.Root,TestSession.Rules),Value("marker"));
                t.Grant(gap:null,write:false);
                t.Send(Value("question"));
                await t.Wait();
                bool Visible()=>TestWire.Text(driver.Requests.Last().Messages).Contains(Value("marker"),StringComparison.Ordinal);
                var admitted=Visible();
                t.Call("revoke",new SessionInput(t.Id),true);
                t.Send(Value("question"));
                await t.Wait();
                return new {admitted,retired=!Visible()};
            }
            case "A07":
            {
                var s=new Conversation(Wire.Id());
                void Commit(Note note)=>s.Apply(new Entry(s.Seq+1,DateTimeOffset.UtcNow,note),Wire.Id());
                Commit(new("created"));
                Commit(new("tool",Value("tool"),Step:Value("call")));
                bool Balanced()
                {
                    var rows=Enumerable.Range(1,6).Select(i=>new HistoryItem(i,"answer",new string('a',600))).ToArray();
                    try { ContextView.Compact(s,rows); return true; }
                    catch (DeskError e) when (e.Code=="TOOL_OPEN") { return false; }
                }
                var afterCall=Balanced();
                Commit(new("toolResult",Step:Value("call")));
                return new {afterCall,afterResult=Balanced()};
            }
            case "A08":
            {
                var text=Value("text");
                var size=x.GetProperty("chunk").GetInt32();
                var stream=Event(GoClient.First,new {content=text},"stop");
                var bytes=Wire.Utf8.GetBytes(stream+Final(GoClient.First));
                await using var valid=new Chunks(bytes,size);
                var frames=new List<string>();
                var reply=await GoStream.ReadAsync(valid,GoClient.First,frames.Add,default);
                await using var broken=new Chunks(Wire.Utf8.GetBytes(stream),size);
                var error=await Assert.ThrowsAsync<ModelError>(()=>GoStream.ReadAsync(broken,GoClient.First,_=>{},default));
                return new {reassembled=string.Concat(frames)==text && reply.Text==text,
                    committed=reply.Calls.Length==0 && reply.Text.Length>0 ? 1 : 0,eofRejected=error.Code=="TRUNCATED"};
            }
            case "A09":
            {
                Assert.Throws<DeskError>(()=>t.Call("stop",new StopInput(t.Id,Wire.Id())));
                t.Send(Value("question"));
                var status=await t.Wait();
                return new {requests=driver.Requests.Count,completed=status.GetProperty("phase").GetString()=="completed"};
            }
            case "A10":
            {
                bool recordedBeforeDispatch=false;
                driver.Observe=turn=>
                {
                    using var inspection=new Journal(t.Store,t.App.Identity,TimeProvider.System);
                    var log=inspection.Read(turn.Session).Events.Where(e=>e.Item.Step==turn.Step)
                        .Select(e=>e.Item.Kind).ToArray();
                    recordedBeforeDispatch=log.SequenceEqual(["modelIntent","dispatch"]);
                };
                t.Send(Value("question"));
                await t.Wait();
                var turn1End=t.Seq;
                var crashedQuestion=Value("crashedQuestion");

                // Simulate a crash after recording accepted/running/modelIntent/dispatch without a terminal event.
                await t.Desk.DisposeAsync();
                string onlyCrashed=Wire.Id();
                long crashedSeq;
                long onlyCrashedSeq;
                using (var raw=new Journal(t.Store,t.App.Identity,TimeProvider.System))
                {
                    var live=raw.Read(t.Id);
                    var task2=Wire.Id();
                    var step2=Wire.Id();
                    raw.Append(live,new Note("accepted",crashedQuestion,task2,JobState.Accepted,Wire.Id(),Wire.Id()));
                    raw.Append(live,new Note("running",Task:task2,Phase:JobState.Running));
                    raw.Append(live,new Note("modelIntent",Task:task2,Step:step2));
                    raw.Append(live,new Note("dispatch",Task:task2,Step:step2));
                    crashedSeq=live.Seq;

                    var single=raw.Create(onlyCrashed,tutorial:true);
                    var soloTask=Wire.Id();
                    var soloStep=Wire.Id();
                    raw.Append(single,new Note("accepted",crashedQuestion,soloTask,JobState.Accepted,Wire.Id(),Wire.Id()));
                    raw.Append(single,new Note("running",Task:soloTask,Phase:JobState.Running));
                    raw.Append(single,new Note("modelIntent",Task:soloTask,Step:soloStep));
                    raw.Append(single,new Note("dispatch",Task:soloTask,Step:soloStep));
                    onlyCrashedSeq=single.Seq;
                }
                t.Desk=new AgentDesk(t.App,[driver,new PracticeModel(true)]);

                var child=Wire.Id();
                t.Call("fork",new {session=t.Id,expected=crashedSeq,child});
                var childSnap=t.Call("snapshot",new {session=child});
                var childHistory=childSnap.GetProperty("history");
                var forkOmitsUnrecoveredTurn=childSnap.GetProperty("seq").GetInt64()==turn1End
                    && !childHistory.GetRawText().Contains(crashedQuestion,StringComparison.Ordinal);

                var rejected=Assert.Throws<DeskError>(()=>t.Call("fork",
                    new {session=onlyCrashed,expected=onlyCrashedSeq,child=Wire.Id()}));
                return new
                {
                    recordedBeforeDispatch,
                    requests=driver.Requests.Count,
                    forkOmitsUnrecoveredTurn,
                    forkRejectsOnlyUnrecoveredTurn=rejected.Code=="NO_TURN"
                };
            }
            case "A11":
            {
                using var log=new Journal(Path.Combine(t.Root,"recover"),"owner",TimeProvider.System);
                var s=log.Create(Wire.Id());
                var task=Wire.Id();
                log.Append(s,new Note("accepted","input",task,JobState.Accepted,Wire.Id(),Wire.Id()));
                log.Append(s,new Note("running",Task:task,Phase:JobState.Running));
                foreach (var step in new[]{"started","pending"})
                    log.Append(s,new Note("tool",Value("tool"),task,Step:Value(step)));
                log.Append(s,new Note("toolStarted",Task:task,Step:Value("started")));
                log.Recover(s);
                var counts=s.Seq;
                log.Recover(s);
                string? Code(string step)=>s.Events.Single(e=>e.Item.Kind=="toolInterrupted" &&
                    e.Item.Step==Value(step)).Item.Code;
                return new {started=Code("started"),pending=Code("pending"),duplicate=s.Seq-counts};
            }
            case "A12":
            {
                Assert.Equal("normal",Value("mode"));
                string[] candidates=["EMPTY_RESPONSE","INVALID_TOOL_ARGUMENTS","RATE_LIMIT","SERVER","TIMEOUT",
                    "TRANSPORT","TRUNCATED","DENIED","NO_ROUTE","UNKNOWN_USAGE","REFUSAL","UNEXPECTED_ROUTE"];
                var retry=candidates.Where(code=>Contracts.Backoff(new ModelError(code,true),1,true,.5)!=null).ToArray();
                var delays=Enumerable.Range(1,8).Select(n=>Contracts.Backoff(new ModelError("SERVER",true),n,true,.5))
                    .OfType<TimeSpan>().Select(d=>(int)d.TotalMilliseconds).ToArray();
                var maximum=Contracts.Backoff(new ModelError("SERVER",true,TimeSpan.FromSeconds(10)),1,true,.5);
                Assert.Null(Contracts.Backoff(new ModelError("SERVER",true,TimeSpan.FromMilliseconds(10001)),1,true,.5));
                return new {retry,delays,retries=delays.Length,maximum=(int)maximum!.Value.TotalMilliseconds};
            }
            case "A13":
            {
                bool fail=false;
                using var log=new Journal(Path.Combine(t.Root,"projection"),"owner",TimeProvider.System)
                {
                    Fault=phase=>{if (fail && phase=="committed:draft") throw new IOException("projection");}
                };
                var good=log.Create(Wire.Id());
                var bad=log.Create(Wire.Id());
                fail=true;
                Assert.Throws<IOException>(()=>log.Append(bad,new Note("draft",Value("bad"))));
                fail=false;
                Assert.True(bad.ReadOnly);
                log.Append(good,new Note("draft",Value("valid")));
                var failedViewPublished=bad.Draft==Value("bad");
                Assert.Equal(Value("bad"),log.Read(bad.Id).Draft);
                return new {healthy=log.Read(good.Id).Draft==Value("valid"),failedViewPublished};
            }
            case "A14":
            {
                t.Editor("install");
                t.Editor("enable");
                t.Grant();
                driver.Calls=["read"];
                t.Send(Value("question"),true);
                var plan=await t.Wait("plan");
                Assert.Equal(x.GetProperty("order")[0].GetString(),Assert.Single(driver.Requests.Last().Tools));
                t.Decide(plan,true);
                var review=await t.Wait("document");
                t.Decide(review,false);
                await t.Wait();
                Assert.False(File.Exists(t.FilePath));
                return new {tools=driver.Requests.Last().Tools};
            }
            default: throw new InvalidDataException(key);
        }
    }
}
