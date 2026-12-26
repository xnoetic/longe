using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// W08/W12 · R-3, R-12. Every model attempt has exactly one end record, written before the task's
// terminal record, whatever ends it: a stop, a revocation, a refusal before sending or a fault.
// The journal is checked with Decisions.Follow, which formal/Formal/Harness.lean replays exhaustively.
public sealed class AttemptTests
{
    private sealed class Script(string mode) : IModel
    {
        internal readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ModelProfile Profile { get; }=new("practice","script","local",false,262144,2048);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            // A credential or ledger failure before the request leaves the process.
            if (mode=="refuse") throw new IOException("keychain locked");
            return Run(onText,token);
        }
        private async Task<Completion> Run(Action<string> onText,CancellationToken token)
        {
            await Task.Yield();
            if (mode is "stop-text" or "revoke-text" or "fault") onText("部分回复");
            Started.TrySetResult();
            if (mode=="fault") throw new IOException("connection reset after sending");
            if (mode=="late")
            {
                // The adapter ignores cancellation and delivers a complete reply after the stop.
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return new Completion("迟到的完整回复",[],new(3,4));
            }
            await Task.Delay(Timeout.Infinite,token);
            throw new InvalidOperationException("unreachable");
        }
    }

    internal static AttemptRecord? Project(JsonElement item)
    {
        string? code=item.TryGetProperty("code",out var c) ? c.GetString() : null;
        return item.GetProperty("kind").GetString() switch
        {
            "modelIntent"=>new(AttemptRecordKind.Intent),
            "settled"=>new(AttemptRecordKind.Close,AttemptClose.Settled),
            "attemptFailed"=>new(AttemptRecordKind.Close,code=="CANCELLED" ? AttemptClose.Stopped : AttemptClose.Failed),
            "modelInterrupted"=>new(AttemptRecordKind.Close,
                code=="MODEL_NOT_STARTED" ? AttemptClose.NotStarted : AttemptClose.Unknown),
            _ when item.TryGetProperty("phase",out var p) && p.ValueKind==JsonValueKind.String=>
                new(AttemptRecordKind.Phase,Phase:Enum.Parse<JobState>(p.GetString()!,true)),
            _=>null,
        };
    }

    // Replays the task's journal through the checker and returns where it ends.
    internal static AttemptTrack Follow(TestSession t,string task)
    {
        var items=t.History().EnumerateArray().Select(e=>e.GetProperty("item"))
            .Where(i=>i.TryGetProperty("task",out var id) && id.GetString()==task).ToArray();
        Assert.Equal("accepted",items[0].GetProperty("kind").GetString());
        AttemptTrack? track=new AttemptTrack(false,JobState.Accepted);
        foreach (var item in items.Skip(1))
        {
            if (Project(item) is not { } record) continue;
            track=Decisions.Follow(track!.Value,record);
            Assert.True(track!=null,"journal rejected at "+item.GetRawText());
        }
        return track!.Value;
    }

    private static JsonElement Single(TestSession t,string task,params string[] kinds)=>Assert.Single(
        t.History().EnumerateArray().Select(e=>e.GetProperty("item")),i=>
            i.TryGetProperty("task",out var id) && id.GetString()==task && kinds.Contains(i.GetProperty("kind").GetString()));

    [Theory]
    [InlineData("stop-silent","stopped","attemptFailed","CANCELLED",false)]
    [InlineData("stop-text","stopped","attemptFailed","CANCELLED",true)]
    [InlineData("revoke-text","stopped","attemptFailed","CANCELLED",false)]
    [InlineData("refuse","failed","modelInterrupted","MODEL_NOT_STARTED",false)]
    [InlineData("fault","failed","modelInterrupted","MODEL_OUTCOME_UNKNOWN",true)]
    [InlineData("late","stopped","attemptFailed","CANCELLED",false)]
    public async Task T06_T08_T09_EveryAttemptEndsOnceBeforeTheTask(string mode,string phase,string kind,string code,bool text)
    {
        var model=new Script(mode);
        await using var t=new TestSession([model]);
        if (mode.StartsWith("revoke",StringComparison.Ordinal)) t.Grant(write:false);
        t.Send();
        var task=t.Current;
        if (mode is not ("refuse" or "fault"))
        {
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (mode.StartsWith("revoke",StringComparison.Ordinal)) t.Call("revoke",new {session=t.Id},true);
            else t.Call("stop",new StopInput(t.Id,task));
            model.Release.TrySetResult();
        }
        var final=await t.Wait();
        Assert.Equal(phase,final.GetProperty("phase").GetString());
        Assert.Equal(new AttemptTrack(false,Enum.Parse<JobState>(phase,true)),Follow(t,task));

        var end=Single(t,task,"settled","attemptFailed","modelInterrupted");
        Assert.Equal(kind,end.GetProperty("kind").GetString());
        Assert.Equal(code,end.GetProperty("code").GetString());
        var kept=end.TryGetProperty("text",out var body) ? body.GetString() : "";
        // S-6. After a revocation no partial reply is kept, even though it had been streamed.
        Assert.Equal(text ? "部分回复" : "",kept);
        if (mode=="late")
        {
            // S-9. The late reply never settles, but its reported usage is not dropped.
            Assert.Empty(t.Notes("settled"));
            Assert.Equal(3,end.GetProperty("usage").GetProperty("input").GetInt32());
        }
        // The end record precedes the terminal record.
        var seq=t.History().EnumerateArray().ToArray();
        long At(string k)=>seq.Single(e=>e.GetProperty("item").GetProperty("kind").GetString()==k &&
            e.GetProperty("item").TryGetProperty("task",out var id) && id.GetString()==task).GetProperty("seq").GetInt64();
        Assert.True(At(kind)<At(phase=="stopped" ? "stopped" : "failed"));
    }

    [Fact]
    public async Task T02_T03_ApprovedDocumentJournalPassesTheAttemptCheck()
    {
        await using var t=new TestSession();
        t.Editor("install"); t.Editor("enable"); t.Grant();
        t.Send(write:true);
        var task=t.Current;
        t.Decide(await t.Wait("plan"),true);
        t.Decide(await t.Wait("document"),true);
        var final=await t.Wait();
        Assert.Equal("completed",final.GetProperty("phase").GetString());
        Assert.Equal(new AttemptTrack(false,JobState.Completed),Follow(t,task));
        Assert.True(t.Notes("settled").Count()>=3);
    }

    private sealed class Gated : IModel
    {
        internal bool Refuse,Condensed;
        internal int Max=200000;
        public ModelProfile Profile=>new("practice","gated","local",false,262144,2048,true,Max);
        public void Preflight(Turn turn)
        {
            if (!Refuse) return;
            Condensed=turn.Messages.Any(m=>m.Content.StartsWith("历史摘录",StringComparison.Ordinal) ||
                m.Content.StartsWith("## Active work",StringComparison.Ordinal));
            throw new DeskError("BUDGET");
        }
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)=>
            Task.FromResult(new Completion(new string('答',400),[],new(1,1)));
    }

    [Fact]
    public async Task T04_RefusedAdmissionLeavesNoTrace()
    {
        var model=new Gated();
        await using var t=new TestSession([model]);
        for (int i=0;i<3;i++) { t.Send("问题 "+i+new string('问',300)); await t.Wait(); }
        var request=t.Request("再问一次");
        var seq=t.Seq;
        // Shrink the window until this submission needs a summary, then refuse it at preflight.
        model.Refuse=true;
        string? code=null;
        foreach (var max in new[]{12000,10000,9000,8000,7000,6000,5500,5000,4500,4000,3500,3000})
        {
            model.Max=max;
            code=(Record.Exception(()=>t.Call("submit",request)) as DeskError)?.Code;
            if (model.Condensed || code is not ("BUDGET" or "CAPACITY")) break;
        }
        Assert.Equal("BUDGET",code);
        Assert.True(model.Condensed);
        Assert.Equal(seq,t.Seq);
        Assert.Empty(t.Notes("summary"));
        // R-2. The same request is still fresh once the reason for refusal is gone.
        model.Refuse=false;
        Assert.Equal("accepted",t.Call("submit",request).GetProperty("state").GetString());
        Assert.Single(t.Notes("summary"));
        await t.Wait();
    }
}