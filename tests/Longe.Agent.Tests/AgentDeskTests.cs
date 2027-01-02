using System.Text.Json;
using Longe.Agent;
using static Longe.Agent.Tests.TestSession;

namespace Longe.Agent.Tests;

public sealed class AgentDeskTests
{
    // S-2 / R-3, R-6. A final text response is valid for a question. During
    // drafting, a successful claim without a document tool call is no proposal.
    private sealed class NoProposal(string statement) : IModel
    {
        private readonly PracticeModel exercise=new();
        public ModelProfile Profile=>exercise.Profile;
        internal int DraftCalls;
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            if (turn.Stage!=Stage.Propose) return exercise.BeginAsync(turn,onText,token);
            DraftCalls++;
            onText(statement);
            return Task.FromResult(new Completion(statement,[],new(4,3)));
        }
    }

    [Theory]
    [InlineData("已经写入文件。")]
    [InlineData("这里是候选的全部内容，但没有工具。")]
    public async Task T02_T13_AnUnverifiedClaimAfterPlanApprovalCannotCompleteADocument(string statement)
    {
        var model=new NoProposal(statement);
        await using var t=new TestSession([model]);
        t.Editor("install");
        t.Editor("enable");
        t.Grant();
        var submission=t.Send(write:true);
        var plan=await t.Wait("plan");
        t.Decide(plan,true);
        var end=await t.Wait();
        Assert.Equal(1,model.DraftCalls);
        Assert.False(File.Exists(t.FilePath));
        Assert.Empty(t.Notes("receipt"));
        Assert.Empty(t.Notes("issuing"));
        Assert.Empty(t.Notes("review"));
        Assert.Equal("failed",end.GetProperty("phase").GetString());
        Assert.Equal("NO_PROPOSAL",Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
        Assert.Empty(t.Notes("answer"));
        Assert.Contains(t.Notes("attemptFailed"),e=>e.GetProperty("text").GetString()==statement);
        Assert.DoesNotContain(statement,t.Call("handoff",new {session=t.Id},true).GetRawText());
        await t.Restart(model);
        Assert.Equal("failed",t.Snapshot().GetProperty("phase").GetString());
        Assert.Equal("accepted",t.Call("submit",submission).GetProperty("state").GetString());
        Assert.Equal(1,model.DraftCalls);
        Assert.False(File.Exists(t.FilePath));
    }

    [Theory]
    [InlineData(10,false)]
    [InlineData(0,false)]
    [InlineData(10,true)]
    public async Task T02_T03_T12_T13_T19_ReadPlanRejectReviewPublishOnceAndHandOff(int gap,bool inject)
    {
        await using var t=new TestSession();
        Assert.False(File.Exists(t.FilePath));
        Assert.Equal("NO_EDITOR",Assert.Throws<DeskError>(()=>t.Grant(gap)).Code);
        t.Grant(gap,write:false,inject:inject);
        Assert.Equal("NO_EDITOR",Assert.Throws<DeskError>(()=>t.Send(write:true)).Code);
        t.Editor("install");
        Assert.Equal("NO_EDITOR",Assert.Throws<DeskError>(()=>t.Send(write:true)).Code);
        t.Editor("enable");
        t.Grant(gap,inject:inject);
        for (int n=0;n<2;n++)
        {
            var input=t.Send(write:true);
            var plan=await t.Wait("plan");
            Assert.Contains(t.Decision,plan.GetProperty("text").GetString());
            Assert.False(File.Exists(t.FilePath));
            Assert.Throws<DeskError>(()=>t.Call("decide",new {session=t.Id,task=t.Current,
                decision=plan.GetProperty("decision").GetString(),approve=true}));
            t.Decide(plan,true);
            var candidate=await t.Wait("document");
            Assert.False(File.Exists(t.FilePath));
            var body=candidate.GetProperty("proposed").GetString()!;
            Assert.Contains(t.Decision,body);
            Assert.Contains("09:59　不可以",body);
            Assert.Contains("10:00　"+(gap==0 ? "可以" : "不可以"),body);
            Assert.Contains("10:09　"+(gap==0 ? "可以" : "不可以"),body);
            Assert.Contains("10:10　可以",body);
            t.Decide(candidate,n==1);
            var result=await t.Wait();
            Assert.Equal(n==0 ? "declined" : "completed",result.GetProperty("phase").GetString());
            Assert.Throws<DeskError>(()=>t.Decide(candidate,n==0));
            Assert.Equal("accepted",t.Call("submit",input).GetProperty("state").GetString());
            Assert.Equal(n==1,File.Exists(t.FilePath));
            if (n==1)
            {
                var bytes=await File.ReadAllBytesAsync(t.FilePath);
                Assert.Equal(Wire.Utf8.GetBytes(body),bytes);
                Assert.Equal(Wire.Hash(bytes),result.GetProperty("document").GetProperty("after").GetString());
            }
        }
        Assert.Single(t.Notes("receipt"));
        Assert.Single(t.Notes("issuing"));
        Assert.Equal(4,t.Notes("toolResult").Count());
        Assert.DoesNotContain("NOT_SELECTED",AgentDesk.Export(t.Store,t.App.Identity)!);
        await t.Restart();
        Assert.Empty(t.Snapshot().GetProperty("sources").EnumerateArray());
        var route=t.Call("handoff",new {session=t.Id},true);
        var planRow=route.GetProperty("history").EnumerateArray().Last(x=>x.GetProperty("kind").GetString()=="plan");
        t.Route("practice-alt",[planRow.GetProperty("seq").GetInt64()]);
        t.Send("昨天采用的决议编号是什么？最早几点，提前一分钟呢？");
        await t.Wait();
        var answer=Assert.Single(t.Notes("answer")).GetProperty("text").GetString();
        Assert.Contains(t.Decision,answer);
        Assert.Contains(gap==0 ? "最早 10:00" : "最早 10:10",answer);
        Assert.Single(t.Notes("issuing"));
        t.Editor("remove");
        t.Grant(gap,write:false);
        Assert.Equal("NO_EDITOR",Assert.Throws<DeskError>(()=>t.Send(write:true)).Code);
        t.Send();
        await t.Wait();
        Assert.Equal(2,t.Notes("answer").Count());
    }

    // S-41, S-5. A replaced document lists its change like a project file. What is written does not depend on it.
    [Fact]
    public async Task S41_AReplacedDocumentListsItsChangeAndANewOneDoesNot()
    {
        await using var t=new TestSession();
        t.Editor("install"); t.Editor("enable");
        async Task<JsonElement> Propose()
        {
            t.Grant();
            t.Send(write:true);
            t.Decide(await t.Wait("plan"),true);
            return await t.Wait("document");
        }
        var created=await Propose();
        Assert.True(created.GetProperty("create").GetBoolean());
        Assert.False(created.TryGetProperty("change",out _));
        t.Decide(created,true);
        await t.Wait();
        var text=created.GetProperty("proposed").GetString()!;
        Assert.Contains("09:59　不可以",text);
        File.WriteAllText(t.FilePath,"\ufeff"+text.Replace("09:59　不可以","09:59　可以").Replace("\n","\r\n"));
        var replaced=await Propose();
        string original=replaced.GetProperty("original").GetString()!,proposed=replaced.GetProperty("proposed").GetString()!;
        var change=replaced.GetProperty("change").Deserialize<LineDiff.Change>(TestWire.Json)!;
        Assert.Equal((1,1,0),(change.Added,change.Removed,change.Hidden));
        Assert.Equal("不",Assert.Single(change.Spots).Rows.Single(r=>r.Mark=='+').Parts[1]);
        Assert.Equal(proposed,ProjectToolsTests.Apply(original,change));
        t.Decide(replaced,true);
        Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
        Assert.Equal(Wire.Utf8.GetBytes("\ufeff"+proposed),await File.ReadAllBytesAsync(t.FilePath));
        Assert.Equal(text.Replace("\n","\r\n"),proposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T02_NoInventedDecision(bool conflict)
    {
        await using var t=new TestSession();
        t.Editor("install"); t.Editor("enable");
        t.Grant(conflict ? 10 : null,conflict:conflict);
        t.Send(write:true);
        await t.Wait();
        Assert.Equal("NEEDS_INPUT",Assert.Single(t.Notes("answer")).GetProperty("code").GetString());
        Assert.Empty(t.Notes("review"));
        Assert.False(File.Exists(t.FilePath));
    }

    [Fact]
    public async Task T04_VoidOrAcceptOnceOldAckDoesNotEatNewDraft()
    {
        await using var t=new TestSession();
        var sealedId=t.Request("相同的内容");
        Assert.Equal("missing",t.Call("lookup",new {session=t.Id,request=sealedId.Request}).GetProperty("state").GetString());
        t.Call("void",sealedId);
        Assert.Equal("voided",t.Call("submit",sealedId).GetProperty("state").GetString());
        Assert.Equal(sealedId.Text,t.Snapshot().GetProperty("draft").GetString());
        var sent=t.Send(sealedId.Text);
        t.Save("下一条不同的输入");
        foreach (var op in new[]{"submit","void","submit"})
        {
            var response=t.Call(op,sent);
            Assert.Equal(t.Current,response.GetProperty("task").GetString());
            Assert.Equal("CONFLICT",Assert.Throws<DeskError>(()=>t.Call(op,sent with {Text="冲突"})).Code);
        }
        await t.Wait();
        Assert.Single(t.Notes("dispatch"));
        Assert.Equal("下一条不同的输入",t.Snapshot().GetProperty("draft").GetString());
        t.Send(sealedId.Text);
        await t.Wait();
        Assert.Equal(2,t.Notes("accepted").Count());
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("revoke")]
    [InlineData("editor")]
    [InlineData("close")]
    public async Task T06_T09_StopAtApproval(string action)
    {
        await using var t=new TestSession();
        t.Editor("install"); t.Editor("enable");
        t.Grant();
        t.Send(write:true);
        t.Decide(await t.Wait("plan"),true);
        var preview=await t.Wait("document");
        switch (action)
        {
            case "stop": t.Call("stop",new{session=t.Id,task=t.Current}); break;
            case "editor": t.Editor("remove"); break;
            case "revoke": t.Call("revoke",new{session=t.Id},true); break;
            case "close": await t.Restart(); break;
        }
        var last=await t.Wait();
        Assert.Equal("stopped",last.GetProperty("phase").GetString());
        Assert.Throws<DeskError>(()=>t.Decide(preview,true));
        Assert.Single(t.Notes("stopped"));
        Assert.False(File.Exists(t.FilePath));
        Assert.Empty(t.Notes("issuing"));
    }

    // D-59. The bundled workbench keeps one session store across development signatures. The document
    // editor chosen under an earlier signature is not carried, and the later one can choose it again.
    [Fact]
    public async Task D59_TheEditorChoiceOfAnEarlierSignatureIsNotCarried()
    {
        await using var t=new TestSession();
        t.Editor("install");
        Assert.Equal("enabled",t.Editor("enable").GetProperty("state").GetString());
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App with {Identity="later@owner",Owners=[t.App.Identity]},[new PracticeModel()]);
        Assert.Equal("absent",t.Call("editor",new {action="inspect"},true).GetProperty("state").GetString());
        Assert.Equal("disabled",t.Editor("install").GetProperty("state").GetString());
        Assert.Equal("enabled",t.Editor("enable").GetProperty("state").GetString());
        Assert.Equal("enabled",t.Snapshot().GetProperty("editor").GetString());
    }

    // S-31 / R-6. A recovered writer can persist a clean stop on shutdown. If
    // storage is still unavailable the next process must reconcile the orphan.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T03_WriterFailureBeforeIntentNeverPublishes(bool stillUnavailable)
    {
        await using var t=new TestSession(logFault:p=>
        {
            if (p=="before:approved" || (stillUnavailable && p=="before:stopping")) throw new IOException();
        });
        t.Editor("install"); t.Editor("enable"); t.Grant();
        t.Send(write:true);
        t.Decide(await t.Wait("plan"),true);
        var review=await t.Wait("document");
        Assert.Throws<DeskError>(()=>t.Decide(review,true));
        await t.Restart();
        Assert.Equal(stillUnavailable,t.Snapshot().GetProperty("orphan").GetBoolean());
        if (stillUnavailable) t.Call("reconcile",new {session=t.Id,expected=t.Seq});
        Assert.Equal(stillUnavailable ? "interrupted" : "stopped",t.Snapshot().GetProperty("phase").GetString());
        Assert.False(File.Exists(t.FilePath));
        Assert.Empty(t.Notes("issuing"));
        Assert.Throws<DeskError>(()=>t.Decide(review,true));
    }

    [Fact]
    public async Task T06_RevocationBeforeGenerationBoundaryPreventsDispatch()
    {
        var waiting=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var t=new TestSession(boundary:async (begin,ct)=>
        {
            waiting.SetResult();
            await Task.Delay(Timeout.Infinite,ct);
            begin();
        });
        t.Grant(write:false);
        t.Send();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(4));
        t.Call("revoke",new {session=t.Id},true);
        await t.Wait();
        Assert.Empty(t.Notes("modelIntent"));
        Assert.Empty(t.Notes("dispatch"));
        Assert.Single(t.Notes("stopped"));
    }
}
