using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// W12. Two controlled orderings, twenty reproducible seeds each, six distinct failure classes.
// No randomness or sleep determines which actor wins a race. Only fixture names are randomized.
public sealed class OrderingTests
{
    public static IEnumerable<object[]> Cases()=>
        from scenario in new[]{"T03","T04","T06","T07","T09","T10"}
        from seed in Enumerable.Range(1,20)
        from first in new[]{true,false}
        select new object[]{scenario,seed,first};

    private sealed class Script(int seed,string scenario,bool first) : IModel
    {
        public ModelProfile Profile { get; }=new("practice","test","local",false,262144,2000);
        internal readonly TaskCompletionSource Reached=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<Turn> Requests=[];
        internal int Calls;
        public async Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Requests.Add(turn);
            Calls++;
            if (scenario=="T09" && Calls==1)
            {
                if (!first) onText("partial-"+seed);
                using var local=token.Register(()=>throw new IOException("cleanup"));
                Reached.TrySetResult();
                await Resume.Task;
                onText("late");
            }
            var tools=turn.Messages.Count(l=>l.Role=="tool");
            var reads=turn.Sources.Length;
            if (turn.Stage==Stage.Propose)
                return new("",[new("proposal",Contracts.Propose,TestWire.Text(
                    new Contracts.ProposalArgs(turn.Target!,"approved-"+seed)))],new(1,1));
            if (reads>0 && (tools==0 || scenario=="T10" && tools==reads))
            {
                var calls=turn.Sources.Select((_,i)=>
                    new ToolCall("slot-"+(scenario=="T10" && first ? 0 : i),Contracts.Read,TestWire.Text(
                        new Contracts.ReadArgs(turn.Sources[(seed+i+tools/reads)%reads].Id))));
                return new("",calls.ToArray(),new(1,2));
            }
            return new("done-"+seed,[],new(1,1));
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task RegressionOrder(string scenario,int seed,bool first)
    {
        if (scenario=="T07")
        {
            await CrashTests.CheckAsync(first?"published":"receipt",first?"Unknown":"Published",true,seed);
            return;
        }
        var model=new Script(seed,scenario,first);
        await using var t=new TestSession([model]);
        var question="受控任务 "+seed;
        if (scenario=="T04")
        {
            var input=t.Request(question);
            var a=t.Call(first?"submit":"void",input);
            var b=t.Call(first?"void":"submit",input);
            Assert.Equal(first?"accepted":"voided",a.GetProperty("state").GetString());
            Assert.Equal(a.GetProperty("state").GetString(),b.GetProperty("state").GetString());
            Assert.Equal("CONFLICT",Assert.Throws<DeskError>(()=>t.Call("submit",input with{Text=question+"?"})).Code);
            await t.Wait();
            Assert.Equal(first?1:0,model.Calls);
            t.Save("next "+seed);
            t.Call("submit",input);
            Assert.Equal("next "+seed,t.Snapshot().GetProperty("draft").GetString());
            return;
        }
        if (scenario=="T09")
        {
            t.Send(question);
            await model.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                var input=new StopInput(t.Id,t.Current);
                t.Call("stop",input);
                Assert.Equal("stopping",t.Call("stop",input).GetProperty("phase").GetString());
            }
            finally { model.Resume.TrySetResult(); }
            await t.Wait();
            Assert.Single(t.Notes("stopping"));
            Assert.Single(t.Notes("stopped"));
            Assert.Empty(t.Notes("answer"));
            // R-3, R-12. Exactly one end record either way, so the trajectory shows "stopped"
            // rather than "pending". Only text actually streamed before the stop is kept.
            var stopped=Assert.Single(t.Notes("attemptFailed"));
            Assert.Equal("CANCELLED",stopped.GetProperty("code").GetString());
            Assert.Equal(first?"":"partial-"+seed,stopped.GetProperty("text").GetString());
            Assert.DoesNotContain("late",t.History().GetRawText());
            t.Send("next-"+seed);
            await t.Wait();
            Assert.Single(t.Notes("answer"));
            return;
        }
        if (scenario=="T10")
        {
            t.Grant(seed,write:false);
            t.Send(question);
            await t.Wait();
            if (first)
            {
                Assert.Empty(t.Notes("tool"));
                Assert.Equal("DUPLICATE_CALL",Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
            }
            else
            {
                var requested=t.Notes("tool").Select(x=>x.GetProperty("step").GetString()).ToArray();
                Assert.Equal(4,requested.Distinct().Count());
                Assert.Equal(requested,t.Notes("toolResult").Select(x=>x.GetProperty("step").GetString()));
                var messages=model.Requests.Last().Messages;
                for (var i=0;i<messages.Length;i++)
                {
                    var calls=messages[i].Calls;
                    if (calls==null) continue;
                    for (int j=0;j<calls.Length;j++)
                    {
                        var result=messages[i+1+j];
                        Assert.Equal(calls[j].Id,result.Correlation);
                        var source=JsonSerializer.Deserialize<ReadResult>(result.Content,TestWire.Json)!;
                        Assert.Equal(Contracts.Parse<Contracts.ReadArgs>(calls[j]).MaterialId,source.Source.Id);
                    }
                }
            }
            return;
        }
        t.Editor("install"); t.Editor("enable"); t.Grant(seed);
        t.Send(question,true);
        t.Decide(await t.Wait("plan"),true);
        var preview=await t.Wait("document");
        if (scenario=="T03")
        {
            t.Decide(preview,first);
            Assert.Throws<DeskError>(()=>t.Decide(preview,!first));
        }
        else
        {
            if (first) t.Decide(preview,true);
            t.Call("revoke",new SessionInput(t.Id),true);
            if (!first) Assert.Throws<DeskError>(()=>t.Decide(preview,true));
        }
        await t.Wait();
        Assert.Equal(first,File.Exists(t.FilePath));
        if (first) Assert.Equal("approved-"+seed,File.ReadAllText(t.FilePath));
        Assert.Equal(first?1:0,t.Notes("issuing").Count());
        Assert.Equal(first?1:0,t.Notes("receipt").Count());
    }
}
