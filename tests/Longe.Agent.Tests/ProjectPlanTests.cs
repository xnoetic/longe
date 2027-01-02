using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// T-98, R-2, R-22, R-27 (#156). Plan mode structured contract, 4th independent decision kind,
// Host atomic confirmation + R-2 idempotent execution, non-blocking execution & TurnCheck linkage.
public sealed class ProjectPlanTests
{
    private sealed class ScriptedModel(params Func<Turn,Completion>[] steps) : IModel
    {
        private int at;
        internal readonly List<Turn> Seen=[];
        public ModelProfile Profile { get; init; } = new("helper","项目模型","local",false,262144,2048,Dialogue:true);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Seen.Add(turn);
            return Task.FromResult(steps[Math.Min(at++,steps.Length-1)](turn));
        }
    }

    private static Func<Turn,Completion> Say(string text)=>_=>new(text,[],new(8,4));
    private static Func<Turn,Completion> Call(params (string Name,object Args)[] calls)=>turn=>new("",
        calls.Select((c,i)=>new ToolCall($"pp-{turn.Messages.Length}-{i}",c.Name,JsonSerializer.Serialize(c.Args,TestWire.Json))).ToArray(),
        new(10,5));

    private static (TestSession T,string Folder) CreateBoundProject(IModel model,string mode="plan")
    {
        var t=new TestSession([new PracticeModel(),model]);
        var folder=Path.Combine(t.Root,"work");
        Directory.CreateDirectory(Path.Combine(folder,"src"));
        File.WriteAllText(Path.Combine(folder,"src/app.txt"),"one\ntwo\n");
        File.WriteAllText(Path.Combine(folder,"src/extra.txt"),"keep\n");
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Call("project",new {session=t.Id,expected=t.Seq,root=folder},true);
        t.Route("helper",[]);
        if (mode!="ask") t.Call("access",new {session=t.Id,expected=t.Seq,mode},true);
        return (t,folder);
    }

    [Theory]
    [InlineData("dotnet test","dotnet test",true)]
    [InlineData("dotnet  test","dotnet test",true)]
    [InlineData("cd src && dotnet test","dotnet test",true)]
    [InlineData("dotnet  test --nologo","dotnet test",false)]
    [InlineData("dotnet test --filter OnlyOne","dotnet test",false)]
    [InlineData("dotnet test || true","dotnet test",false)]
    [InlineData("dotnet test; echo ok","dotnet test",false)]
    [InlineData("dotnet test | head","dotnet test",false)]
    [InlineData("dotnet test 2>&1","dotnet test",true)]
    [InlineData("dotnet test > build.log 2>&1","dotnet test",true)]
    [InlineData("dotnet test 2>&1 | tail -n 20","dotnet test",false)]
    [InlineData("dotnet test --filter OnlyOne 2>&1","dotnet test",false)]
    [InlineData("dotnet test < input.txt","dotnet test",false)]
    [InlineData("cmake ..","make",false)]
    [InlineData("echo dotnet test","dotnet test",false)]
    [InlineData("dotnet testing","dotnet test",false)]
    public void PlannedCommandMatchesOnlyAWholeCommandSegment(string ran,string planned,bool expected)=>
        Assert.Equal(expected,ProjectPlan.MatchesCommand(ran,planned));

    [Fact]
    public async Task ProposePlanOnlyOfferedInPlanModeAndExclusiveStepReadOnly()
    {
        var model=new ScriptedModel(Say("ok"));
        var (t,_)=CreateBoundProject(model,mode:"ask");
        await using var _=t;

        foreach (var mode in new[]{"ask","acceptEdits","full"})
        {
            t.Call("access",new {session=t.Id,expected=t.Seq,mode},true);
            t.Send("看看项目 "+mode);
            await t.Wait();
            Assert.DoesNotContain(ProjectPlan.Tool,model.Seen[^1].Tools);
        }

        t.Call("access",new {session=t.Id,expected=t.Seq,mode="plan"},true);
        t.Send("先出个计划");
        await t.Wait();
        var planTools=model.Seen[^1].Tools;
        Assert.Contains(ProjectPlan.Tool,planTools);
        Assert.DoesNotContain(ProjectTools.WriteFile,planTools);
        Assert.DoesNotContain(ProjectTools.Edit,planTools);
        Assert.DoesNotContain(ProjectTools.Run,planTools);

        // Calling propose_plan together with another tool in the same step is refused (exclusive step).
        var badModel=new ScriptedModel(
            Call(
                (ProjectTools.ReadFile,new {path="src/app.txt"}),
                (ProjectPlan.Tool,new
                {
                    goal="改 app.txt",
                    criteria=new[]{"含 two -> TWO"},
                    outOfScope=new[]{"不动 extra.txt"},
                    plannedFiles=new[]{"src/app.txt"},
                    verifyCommands=new[]{"echo ok"}
                })));
        var (t2,_)=CreateBoundProject(badModel,mode:"plan");
        await using var __=t2;
        t2.Send("并排调两个工具");
        var end=await t2.Wait();
        Assert.Equal("failed",end.GetProperty("phase").GetString());
    }

    [Fact]
    public async Task FourDecisionKindsMutuallyIncompatibleAndAtomicFreshnessChecksHaveZeroSideEffects()
    {
        var model=new ScriptedModel(
            Call((ProjectPlan.Tool,new
            {
                goal="更新 src/app.txt",
                criteria=new[]{"two 变为 TWO","反例：空输入不崩溃"},
                outOfScope=new[]{"不改动 README"},
                plannedFiles=new[]{"src/app.txt"},
                verifyCommands=new[]{"echo verify"}
            })),
            Say("完成"));

        var (t,_)=CreateBoundProject(model,mode:"plan");
        await using var _=t;
        t.Send("做计划");
        var preview=await t.Wait("projectPlan");
        Assert.Equal("projectPlan",preview.GetProperty("kind").GetString());
        var decision=preview.GetProperty("decision").GetString()!;
        var digest=preview.GetProperty("digest").GetString()!;
        var expectedSeq=preview.GetProperty("expectedSeq").GetInt64();
        var permRev=preview.GetProperty("permissionRevision").GetString()!;
        var gen=preview.GetProperty("generation").GetInt64();
        var taskId=t.Current;

        // Signed page (owner: false) CANNOT confirm, switch mode, or answer a projectPlan decision.
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("decide",new
        {
            session=t.Id,task=taskId,decision,approve=true,mode="acceptEdits",
            expectedKind="projectPlan",planDigest=digest,expectedSeq,permissionRevision=permRev,generation=gen
        },owner:false)).Code);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("answer",new
        {
            session=t.Id,task=taskId,decision,answers=Array.Empty<object>()
        },owner:false)).Code);

        // Cross-kind submission (plan / document / action against projectPlan) -> DENIED, zero side effects.
        foreach (var wrongKind in new[]{"plan","document","action"})
        {
            Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("decide",new
            {
                session=t.Id,task=taskId,decision,approve=true,mode="acceptEdits",
                expectedKind=wrongKind,planDigest=digest,expectedSeq,permissionRevision=permRev,generation=gen
            },owner:true)).Code);
        }

        // Invalid modes (missing / plan / full) -> BAD_INPUT, zero side effects.
        Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(()=>t.Call("decide",new
        {
            session=t.Id,task=taskId,decision,approve=true,
            expectedKind="projectPlan",planDigest=digest,expectedSeq,permissionRevision=permRev,generation=gen
        },owner:true)).Code);
        foreach (var badMode in new[]{"plan","full"})
        {
            Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(()=>t.Call("decide",new
            {
                session=t.Id,task=taskId,decision,approve=true,mode=badMode,
                expectedKind="projectPlan",planDigest=digest,expectedSeq,permissionRevision=permRev,generation=gen
            },owner:true)).Code);
        }

        // Stale atomic fields (digest / expectedSeq / permissionRevision / generation) -> STALE, zero side effects.
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("decide",new
        {
            session=t.Id,task=taskId,decision,approve=true,mode="acceptEdits",
            expectedKind="projectPlan",planDigest="wrong-digest",expectedSeq,permissionRevision=permRev,generation=gen
        },owner:true)).Code);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("decide",new
        {
            session=t.Id,task=taskId,decision,approve=true,mode="acceptEdits",
            expectedKind="projectPlan",planDigest=digest,expectedSeq=expectedSeq-1,permissionRevision=permRev,generation=gen
        },owner:true)).Code);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("decide",new
        {
            session=t.Id,task=taskId,decision,approve=true,mode="acceptEdits",
            expectedKind="projectPlan",planDigest=digest,expectedSeq,permissionRevision="wrong-rev",generation=gen
        },owner:true)).Code);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("decide",new
        {
            session=t.Id,task=taskId,decision,approve=true,mode="acceptEdits",
            expectedKind="projectPlan",planDigest=digest,expectedSeq,permissionRevision=permRev,generation=gen+1
        },owner:true)).Code);

        // Verify ZERO side effects: still pending projectPlan, still plan mode, no activePlan, only 1 accepted turn.
        var snapStillWaiting=t.Snapshot();
        Assert.Equal("projectPlan",snapStillWaiting.GetProperty("pending").GetString());
        Assert.Equal("plan",snapStillWaiting.GetProperty("access").GetString());
        Assert.False(snapStillWaiting.TryGetProperty("activePlan",out var ap1));
        Assert.Single(t.Notes("accepted"));

        // Concurrent mode switch in another window makes the old confirmation sheet STALE with zero side effects.
        t.Call("access",new {session=t.Id,expected=t.Seq,mode="ask"},true);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("decide",new
        {
            session=t.Id,task=taskId,decision,approve=true,mode="acceptEdits",
            expectedKind="projectPlan",planDigest=digest,expectedSeq,permissionRevision=permRev,generation=gen
        },owner:true)).Code);
        Assert.False(t.Snapshot().TryGetProperty("activePlan",out var ap2));
        Assert.Single(t.Notes("accepted"));
    }

    [Fact]
    public async Task ReviseThenAcceptIdempotentlyStartsOneExecutionAndTurnCheckMarksOutOfPlanAndUnrunCommands()
    {
        var model=new ScriptedModel(
            // Step 1 (plan turn): initial draft
            Call((ProjectPlan.Tool,new
            {
                goal="初版计划",
                criteria=new[]{"完成修改"},
                outOfScope=Array.Empty<string>(),
                plannedFiles=new[]{"src/app.txt"},
                verifyCommands=new[]{"echo RUN_TEST_1"}
            })),
            // Step 2 (plan turn after revise): revised draft
            Call((ProjectPlan.Tool,new
            {
                goal="把 two 改成 TWO 并跑验证",
                criteria=new[]{"src/app.txt 中 two 变为 TWO","反例：未改行保持不变"},
                outOfScope=new[]{"不改动 src/extra.txt"},
                plannedFiles=new[]{"src/app.txt"},
                verifyCommands=new[]{"echo RUN_TEST_1","echo RUN_TEST_2"}
            })),
            // Step 3 (execution turn, acceptEdits): read both files
            Call((ProjectTools.ReadFile,new {path="src/app.txt"}),(ProjectTools.ReadFile,new {path="src/extra.txt"})),
            // Step 4 (execution turn, acceptEdits): edit planned file AND out-of-plan file (MUST NOT be blocked!)
            Call(
                (ProjectTools.Edit,new {path="src/app.txt",old="two",@new="TWO"}),
                (ProjectTools.Edit,new {path="src/extra.txt",old="keep",@new="CHANGED_OUT_OF_PLAN"})),
            // Step 5 (execution turn): run only RUN_TEST_1 (leave RUN_TEST_2 unrun!)
            Call((ProjectTools.Run,new {command="echo RUN_TEST_1",timeoutSeconds=20})),
            // Step 6: finish execution turn
            Say("执行完毕"),
            // Step 6b (#419): the one work order names RUN_TEST_2; the executor says why it stops here
            Say("RUN_TEST_2 这里跑不了，先交给你看。"),
            // Step 7: a later, unrelated task in the same session
            Call((ProjectTools.Edit,new {path="src/extra.txt",old="CHANGED_OUT_OF_PLAN",@new="LATER"})),
            Say("另一件事做完了"));

        var (t,folder)=CreateBoundProject(model,mode:"plan");
        await using var _=t;
        t.Send("帮我规划修改");

        // 1. Revise with advice -> stays in plan mode, model receives balanced tool reply and proposes revised draft.
        var firstPreview=await t.Wait("projectPlan");
        t.Call("decide",new
        {
            session=t.Id,task=t.Current,decision=firstPreview.GetProperty("decision").GetString(),
            approve=false,revise="补上反例和 RUN_TEST_2",expectedKind="projectPlan",
            planDigest=firstPreview.GetProperty("digest").GetString(),
            expectedSeq=firstPreview.GetProperty("expectedSeq").GetInt64(),
            permissionRevision=firstPreview.GetProperty("permissionRevision").GetString(),
            generation=firstPreview.GetProperty("generation").GetInt64()
        },owner:true);
        Assert.Equal("plan",t.Snapshot().GetProperty("access").GetString());

        // 2. Accept revised plan and switch to acceptEdits atomically.
        var preview=await t.Wait("projectPlan");
        var planTask=t.Current;
        var decision=preview.GetProperty("decision").GetString()!;
        var digest=preview.GetProperty("digest").GetString()!;
        var expectedSeq=preview.GetProperty("expectedSeq").GetInt64();
        var permRev=preview.GetProperty("permissionRevision").GetString()!;
        var gen=preview.GetProperty("generation").GetInt64();

        var acceptPayload=new
        {
            session=t.Id,task=planTask,decision,approve=true,mode="acceptEdits",
            expectedKind="projectPlan",planDigest=digest,expectedSeq,permissionRevision=permRev,generation=gen
        };
        var receipt1=t.Call("decide",acceptPayload,owner:true);
        Assert.False(receipt1.GetProperty("replayed").GetBoolean());
        var execReqId=receipt1.GetProperty("executionRequestId").GetString()!;
        var execTaskId=receipt1.GetProperty("executionTaskId").GetString()!;
        Assert.Equal(ProjectPlan.ExecutionRequestId(decision),execReqId);
        Assert.Equal("acceptEdits",receipt1.GetProperty("mode").GetString());

        // 3. Double-click / second-window replay returns original receipt with ZERO second task!
        var receipt2=t.Call("decide",acceptPayload,owner:true);
        Assert.True(receipt2.GetProperty("replayed").GetBoolean());
        Assert.Equal(execReqId,receipt2.GetProperty("executionRequestId").GetString());
        Assert.Equal(execTaskId,receipt2.GetProperty("executionTaskId").GetString());
        Assert.Equal(2,t.Notes("accepted").Count()); // 1 plan turn + 1 execution turn ONLY

        // Opposite mode or rejection replay on same decision -> STALE.
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("decide",new
        {
            session=t.Id,task=planTask,decision,approve=true,mode="ask",expectedKind="projectPlan"
        },owner:true)).Code);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("decide",new
        {
            session=t.Id,task=planTask,decision,approve=false,expectedKind="projectPlan"
        },owner:true)).Code);

        // Execution turn in acceptEdits edits BOTH planned and out-of-plan files without asking,
        // then pauses for approval on run_command (since acceptEdits asks on commands).
        var cmdReview=await t.Wait("action");
        t.Decide(cmdReview,true);
        var done=await t.Wait();
        Assert.Equal("completed",done.GetProperty("phase").GetString());

        // Verify out-of-plan file was NOT blocked under acceptEdits.
        Assert.Equal("one\nTWO\n",File.ReadAllText(Path.Combine(folder,"src/app.txt")));
        Assert.Equal("CHANGED_OUT_OF_PLAN\n",File.ReadAllText(Path.Combine(folder,"src/extra.txt")));

        // Verify activePlan contract is frozen in Snapshot and injected into execution turn system prompt.
        var activePlan=done.GetProperty("activePlan");
        Assert.Equal("把 two 改成 TWO 并跑验证",activePlan.GetProperty("goal").GetString());
        Assert.Equal("acceptEdits",activePlan.GetProperty("targetMode").GetString());
        Assert.Contains("[当前计划契约",model.Seen[2].Messages[0].Content);

        // Verify #151 Turn Check Card marks src/extra.txt as OutOfPlan and echo RUN_TEST_2 as missingVerifyCommands.
        var checks=done.GetProperty("turnChecks").EnumerateArray().ToArray();
        var execCheck=checks.Last();
        Assert.Equal(execTaskId,execCheck.GetProperty("task").GetString());
        Assert.Equal(1,execCheck.GetProperty("outOfPlanCount").GetInt32());
        var files=execCheck.GetProperty("files").EnumerateArray().ToArray();
        Assert.False(files.Single(f=>f.GetProperty("path").GetString()=="src/app.txt").GetProperty("outOfPlan").GetBoolean());
        Assert.True(files.Single(f=>f.GetProperty("path").GetString()=="src/extra.txt").GetProperty("outOfPlan").GetBoolean());
        Assert.Equal(["echo RUN_TEST_2"],execCheck.GetProperty("missingVerifyCommands").EnumerateArray().Select(x=>x.GetString()!).ToArray());
        // S-108 (#419). One work order named the unrun command and the out-of-plan file; the turn then ended as it stood.
        var order=Assert.Single(t.Notes("workOrder"));
        Assert.Equal(execTaskId,order.GetProperty("task").GetString());
        Assert.Contains("`echo RUN_TEST_2`",order.GetProperty("text").GetString());
        Assert.Contains("src/extra.txt",order.GetProperty("text").GetString());
        Assert.DoesNotContain("`echo RUN_TEST_1`",order.GetProperty("text").GetString());

        // A later task is not held to the old plan: no contract in its prompt, nothing marked 计划外.
        t.Send("顺手把 extra 改掉");
        var later=await t.Wait();
        Assert.Equal("completed",later.GetProperty("phase").GetString());
        Assert.DoesNotContain("[当前计划契约",model.Seen.Last().Messages[0].Content);
        Assert.False(later.TryGetProperty("activePlan",out var stale) && stale.ValueKind==JsonValueKind.Object);
        var laterCheck=later.GetProperty("turnChecks").EnumerateArray().Last();
        Assert.False(laterCheck.TryGetProperty("outOfPlanCount",out var outCount) && outCount.GetInt32()>0);
        Assert.False(laterCheck.TryGetProperty("missingVerifyCommands",out var missing) &&
            missing.ValueKind==JsonValueKind.Array && missing.GetArrayLength()>0);
        Assert.DoesNotContain(laterCheck.GetProperty("files").EnumerateArray(),
            f=>f.TryGetProperty("outOfPlan",out var o) && o.GetBoolean());
    }

    [Fact]
    public async Task RejectProjectPlanKeepsPlanModeAndStartsNoExecution()
    {
        var model=new ScriptedModel(
            Call((ProjectPlan.Tool,new
            {
                goal="要被拒绝的计划",
                criteria=new[]{"a"},
                outOfScope=Array.Empty<string>(),
                plannedFiles=new[]{"src/app.txt"},
                verifyCommands=Array.Empty<string>()
            })));
        var (t,_)=CreateBoundProject(model,mode:"plan");
        await using var _=t;
        t.Send("出个计划");
        var preview=await t.Wait("projectPlan");
        t.Call("decide",new
        {
            session=t.Id,task=t.Current,decision=preview.GetProperty("decision").GetString(),
            approve=false,expectedKind="projectPlan",
            planDigest=preview.GetProperty("digest").GetString(),
            expectedSeq=preview.GetProperty("expectedSeq").GetInt64(),
            permissionRevision=preview.GetProperty("permissionRevision").GetString(),
            generation=preview.GetProperty("generation").GetInt64()
        },owner:true);
        var done=await t.Wait();
        Assert.Equal("declined",done.GetProperty("phase").GetString());
        Assert.Equal("plan",done.GetProperty("access").GetString());
        Assert.False(done.TryGetProperty("activePlan",out var ap3));
        Assert.Single(t.Notes("accepted"));
    }

    // S-108, R-27 (#419). Accept a frozen plan with one verification command and return the execution task id.
    private static async Task<string> AcceptPlan(TestSession t,string mode="acceptEdits")
    {
        var preview=await t.Wait("projectPlan");
        var receipt=t.Call("decide",new
        {
            session=t.Id,task=t.Current,decision=preview.GetProperty("decision").GetString(),approve=true,mode,
            expectedKind="projectPlan",planDigest=preview.GetProperty("digest").GetString(),
            expectedSeq=preview.GetProperty("expectedSeq").GetInt64(),
            permissionRevision=preview.GetProperty("permissionRevision").GetString(),
            generation=preview.GetProperty("generation").GetInt64()
        },owner:true);
        return receipt.GetProperty("executionTaskId").GetString()!;
    }

    private static Func<Turn,Completion> Plan(string verify)=>Call((ProjectPlan.Tool,new
    {
        goal="把 two 改成 TWO",criteria=new[]{"src/app.txt 中 two 变为 TWO"},outOfScope=Array.Empty<string>(),
        plannedFiles=new[]{"src/app.txt"},verifyCommands=new[]{verify}
    }));

    [Fact]
    public async Task S108_AForgottenVerificationIsSentBackOnceAndThenRunsInTheSameTurn()
    {
        var model=new ScriptedModel(
            Plan("grep -q TWO src/app.txt"),
            Call((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Call((ProjectTools.Edit,new {path="src/app.txt",old="two",@new="TWO"})),
            Say("已完成。"),
            Call((ProjectTools.Run,new {command="grep -q TWO src/app.txt",timeoutSeconds=20})),
            Say("补跑通过。"));
        var (t,_)=CreateBoundProject(model);
        await using var _t=t;
        t.Send("把 two 改成 TWO");
        var exec=await AcceptPlan(t);
        t.Decide(await t.Wait("action"),true);
        var done=await t.Wait();
        Assert.Equal("completed",done.GetProperty("phase").GetString());
        var order=Assert.Single(t.Notes("workOrder"));
        Assert.Contains("`grep -q TWO src/app.txt`",order.GetProperty("text").GetString());
        Assert.Contains("末次写入是第",order.GetProperty("text").GetString());
        // The executor saw the order as the next input of the same turn.
        Assert.Contains(model.Seen,turn=>turn.Messages[^1].Role=="user" && turn.Messages[^1].Content.StartsWith("宿主核对计划契约",StringComparison.Ordinal));
        Assert.Equal(2,t.Notes("accepted").Count());
        var check=done.GetProperty("turnChecks").EnumerateArray().Single(c=>c.GetProperty("task").GetString()==exec);
        Assert.False(check.TryGetProperty("missingVerifyCommands",out var left) && left.ValueKind==JsonValueKind.Array);
        Assert.Equal("post_write_zero",check.GetProperty("statusKind").GetString());
        // What it said before being sent back is kept, in front of the work order.
        Assert.Equal(["已完成。","补跑通过。"],t.Notes("answer").Where(n=>n.GetProperty("task").GetString()==exec).Select(n=>n.GetProperty("text").GetString()!).ToArray());
    }

    [Fact]
    public async Task S108_AfterOneWorkOrderTheTurnEndsAndTheCardStaysYellow()
    {
        var model=new ScriptedModel(
            Plan("grep -q TWO src/app.txt"),
            Call((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Call((ProjectTools.Edit,new {path="src/app.txt",old="two",@new="TWO"})),
            Say("已完成。"),
            Say("还是没跑，交给你。"));
        var (t,_)=CreateBoundProject(model);
        await using var _t=t;
        t.Send("把 two 改成 TWO");
        var exec=await AcceptPlan(t);
        var done=await t.Wait();
        Assert.Equal("completed",done.GetProperty("phase").GetString());
        Assert.Single(t.Notes("workOrder"));
        Assert.Equal(["已完成。","还是没跑，交给你。"],t.Notes("answer").Where(n=>n.GetProperty("task").GetString()==exec).Select(n=>n.GetProperty("text").GetString()!).ToArray());
        var check=done.GetProperty("turnChecks").EnumerateArray().Single(c=>c.GetProperty("task").GetString()==exec);
        Assert.Equal("warning",check.GetProperty("statusTone").GetString());
        Assert.Equal(["grep -q TWO src/app.txt"],check.GetProperty("missingVerifyCommands").EnumerateArray().Select(x=>x.GetString()!).ToArray());
    }

    [Fact]
    public async Task S108_ADeniedCommandOrNoPlanMeansNoWorkOrder()
    {
        // Denied: the user refused the verification command, the executor explains and the turn ends at once.
        var model=new ScriptedModel(
            Plan("grep -q TWO src/app.txt"),
            Call((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Call((ProjectTools.Edit,new {path="src/app.txt",old="two",@new="TWO"})),
            Call((ProjectTools.Run,new {command="grep -q TWO src/app.txt",timeoutSeconds=20})),
            Say("你没让跑验证，我先停在这里。"));
        var (t,_)=CreateBoundProject(model);
        await using (t)
        {
            t.Send("把 two 改成 TWO");
            await AcceptPlan(t);
            t.Decide(await t.Wait("action"),false);
            Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
            Assert.Empty(t.Notes("workOrder"));
        }
        // No plan: an ordinary edit that never ran a command is not sent back.
        var plain=new ScriptedModel(
            Call((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Call((ProjectTools.Edit,new {path="src/app.txt",old="two",@new="TWO"})),
            Say("改好了。"));
        var (u,_)=CreateBoundProject(plain,mode:"acceptEdits");
        await using (u)
        {
            u.Send("把 two 改成 TWO");
            Assert.Equal("completed",(await u.Wait()).GetProperty("phase").GetString());
            Assert.Empty(u.Notes("workOrder"));
            Assert.Equal(3,plain.Seen.Count);
        }
    }
}
