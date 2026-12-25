using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Longe.Agent;

namespace Longe.Agent.Tests;

// D-84, R-22, #152. Oversized (>32 KiB) run_command outputs materialize to #61 ArtifactStore (<=4 MiB cap),
// read_tool_output slices via offset/limit/NonBacktracking regex, Evaluate policy checks, IStorageGate pause
// fallback, REVOKED/CLEANED/cross-session distinction, and Shorten() retaining ArtifactId.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability","CA1416",Justification="Longe runs on macOS and Linux.")]
public sealed class CommandOutputArtifactsTests
{
    private sealed class Scripted(ModelProfile profile,params Func<Turn,Completion>[] steps) : IModel
    {
        private int at;
        internal readonly List<Turn> Seen=[];
        public ModelProfile Profile { get; }=profile;
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Seen.Add(turn);
            return Task.FromResult(steps[Math.Min(at++,steps.Length-1)](turn));
        }
    }

    private sealed class ToggleStorageGate : IStorageGate
    {
        public bool AllowsRequest { get; set; } = true;
        public bool AllowsAutomatic { get; set; } = true;
        public bool AllowsChange { get; set; } = true;
        public int ReportedCount { get; private set; }
        public bool Report(Exception error,string domain) { ReportedCount++; return true; }
    }

    private static ModelProfile LocalProfile(int capacity=262144,int reserve=2048,int maxInput=200000)=>
        new("helper","项目模型","local",false,capacity,reserve,Dialogue:true,MaxInput:maxInput);

    private static Func<Turn,Completion> Say(string text)=>_=>new(text,[],new(1,1));
    private static Func<Turn,Completion> Use(params (string Name,object Args)[] calls)=>turn=>new("",
        calls.Select((c,i)=>new ToolCall($"c{turn.Messages.Length}-{i}",c.Name,JsonSerializer.Serialize(c.Args,TestWire.Json))).ToArray(),new(1,1));

    [Fact]
    public void EvaluateAllowsAllFourLongeModesAndDeniesProbesOnly()
    {
        foreach (var mode in Enum.GetValues<AccessMode>())
        {
            Assert.Equal(ToolPolicy.AllowInProject,ProjectTools.Evaluate(mode,ProjectTools.ReadToolOutput,probesOnly:false));
            Assert.Equal(ToolPolicy.Deny,ProjectTools.Evaluate(mode,ProjectTools.ReadToolOutput,probesOnly:true));
        }
    }

    [Fact]
    public async Task OversizedCommandOutputPersistsToArtifactStoreAndModelReadsMiddleErrorViaReadToolOutput()
    {
        string? capturedArtifactId=null;
        var model=new Scripted(LocalProfile(),
            // Step 1: run command producing ~48 KiB with the critical assertion constructed dynamically in stdout (not literally in command text).
            Use((ProjectTools.Run,new
            {
                command="python3 -c \"m='MID'+'_'+'FAILURE: AssertionError expected 42 got 99'; print('\\n'.join([f'HEAD_{i:04d} ' + 'A'*60 for i in range(260)] + [m] + [f'TAIL_{i:04d} ' + 'B'*60 for i in range(420)]))\""
            })),
            // Step 2: model extracts ArtifactId from inline notice and reads the omitted middle line via read_tool_output.
            turn=>
            {
                var toolMsg=turn.Messages.Last(m=>m.Role=="tool").Content;
                // Middle failure was omitted from the 32 KiB inline preview...
                Assert.DoesNotContain("MID_FAILURE",toolMsg);
                var m=Regex.Match(toolMsg,@"产物=([0-9a-f]{32})");
                Assert.True(m.Success,toolMsg);
                capturedArtifactId=m.Groups[1].Value;
                return new("",[new ToolCall("r-mid",ProjectTools.ReadToolOutput,
                    JsonSerializer.Serialize(new {artifactId=capturedArtifactId,pattern="MID_FAILURE"}))],new(1,1));
            },
            // Step 3: confirm read_tool_output returned the exact middle line.
            turn=>
            {
                var readMsg=turn.Messages.Last(m=>m.Role=="tool").Content;
                Assert.Contains("MID_FAILURE: AssertionError expected 42 got 99",readMsg);
                return new("已定位中间段报错。",[],new(1,1));
            });

        await using var t=new TestSession([new PracticeModel(),model]);
        var project=Path.Combine(t.Root,"work");
        Directory.CreateDirectory(project);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Call("project",new {session=t.Id,expected=t.Seq,root=project},true);
        t.Call("access",new {session=t.Id,expected=t.Seq,mode="full"},true);
        t.Route("helper",[]);

        t.Send("运行长输出测试并读取中间报错");
        var end=await t.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        Assert.NotNull(capturedArtifactId);

        // Journal contains structured ArtifactRef & truncation metadata, NEVER raw output body.
        var historyText=t.History().GetRawText();
        Assert.Contains(capturedArtifactId!,historyText);
        Assert.DoesNotContain("MID_FAILURE: AssertionError expected 42 got 99",historyText);
        var runNote=t.Notes("toolResult").First();
        Assert.Contains("已截断",runNote.GetProperty("text").GetString());
        var artRef=Assert.Single(runNote.GetProperty("artifacts").EnumerateArray());
        Assert.Equal(capturedArtifactId,artRef.GetProperty("artifactId").GetString());
        Assert.True(artRef.GetProperty("truncated").GetBoolean());

        // Cross-session read_tool_output is strictly DENIED.
        var otherModel=new Scripted(LocalProfile(),
            Use((ProjectTools.ReadToolOutput,new {artifactId=capturedArtifactId})),
            Say("跨会话已拒"));
        await using var tOther=new TestSession([new PracticeModel(),otherModel]);
        var otherProject=Path.Combine(tOther.Root,"work");
        Directory.CreateDirectory(otherProject);
        // Copy artifact store dir so the artifact file exists physically, proving session isolation is enforced.
        var srcArts=Path.Combine(t.Store,"artifacts");
        var dstArts=Path.Combine(tOther.Store,"artifacts");
        Directory.CreateDirectory(dstArts);
        foreach (var f in Directory.EnumerateFiles(srcArts))
            File.Copy(f,Path.Combine(dstArts,Path.GetFileName(f)),true);

        tOther.Id=Wire.Id();
        tOther.Call("create",new {session=tOther.Id});
        tOther.Call("project",new {session=tOther.Id,expected=tOther.Seq,root=otherProject},true);
        tOther.Route("helper",[]);
        tOther.Send("尝试越权读取另一会话产物");
        await tOther.Wait();
        Assert.Contains("DENIED",otherModel.Seen[1].Messages.Last(m=>m.Role=="tool").Content);
    }

    [Fact]
    public async Task StoragePausedFallbackRevokedAndCleanedStatesAreDistinguished()
    {
        var gate=new ToggleStorageGate();
        string? artId=null;
        var model=new Scripted(LocalProfile(),
            // Step 1: run oversized command while gate allows writes -> materializes artifact.
            Use((ProjectTools.Run,new
            {
                command="python3 -c \"print('\\n'.join([f'LINE_{i:04d} ' + 'X'*70 for i in range(600)]))\""
            })),
            turn=>
            {
                var toolMsg=turn.Messages.Last(m=>m.Role=="tool").Content;
                artId=Regex.Match(toolMsg,@"产物=([0-9a-f]{32})").Groups[1].Value;
                return new("第一条落盘完成。",[],new(1,1));
            });

        await using var t=new TestSession([new PracticeModel(),model],storage:gate);
        var project=Path.Combine(t.Root,"work");
        Directory.CreateDirectory(project);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Call("project",new {session=t.Id,expected=t.Seq,root=project},true);
        t.Call("access",new {session=t.Id,expected=t.Seq,mode="full"},true);
        t.Route("helper",[]);

        t.Send("生成产物");
        await t.Wait();
        Assert.False(string.IsNullOrEmpty(artId));
        var step=t.Notes("toolResult").First().GetProperty("step").GetString()!;

        // Simulate restart / memory eviction by clearing RAM outputs via new AgentDesk on the same store!
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App,[new PracticeModel(),model],TimeProvider.System);
        // Same session output RPC still resolves full output from ArtifactStore after restart!
        var restored=t.Call("output",new {session=t.Id,step});
        Assert.Contains("LINE_0300",restored.GetProperty("text").GetString());

        // Mark artifact CLEANED (simulating #160 storage cleanup) -> returns CLEANED, NOT HISTORY_BROKEN or NOT_FOUND!
        var store=new ArtifactStore(Path.Combine(t.Store,"artifacts"),t.App.Identity);
        store.MarkCleaned(artId!);
        var afterClean=t.Call("output",new {session=t.Id,step});
        Assert.False(afterClean.TryGetProperty("text",out var cleanedText) && cleanedText.ValueKind==JsonValueKind.String);
        Assert.Equal("CLEANED",afterClean.GetProperty("status").GetString());

        // Revocation returns REVOKED.
        t.Call("revoke",new {session=t.Id},true);
        var afterRevoke=t.Call("output",new {session=t.Id,step});
        Assert.Equal("REVOKED",afterRevoke.GetProperty("status").GetString());

        // STORAGE_PAUSED fallback when MaterializeCommandOutput runs with AllowsChange=false: never throws, marks StoragePaused.
        gate.AllowsChange=false;
        var convo=new Conversation(Wire.Id());
        var (none,paused)=store.MaterializeCommandOutput(convo,AccessGrant.Empty("ws","helper"),"1/1/a/0/c","echo hi",
            new string('Z',40_000),0,8000,gate);
        Assert.Null(none);
        Assert.True(paused);
    }

    [Fact]
    public async Task ShortenPreservesArtifactIdSoModelCanStillReadOmittedCommandOutput()
    {
        string? artId=null;
        var model=new Scripted(LocalProfile(capacity:48000,reserve:2000,maxInput:44000),
            // Step 1: oversized command output -> materialized artifact
            Use((ProjectTools.Run,new
            {
                command="python3 -c \"print('\\n'.join([f'L{i:04d} ' + 'M'*65 for i in range(250)] + ['SECRET_MIDDLE_TOKEN_777'] + [f'R{i:04d} ' + 'N'*65 for i in range(400)]))\""
            })),
            // Steps 2-6: read 5 padded files so Step 1 falls outside SkipLast(4) and triggers Shorten()
            Use((ProjectTools.ReadFile,new {path="p1.txt"})),
            Use((ProjectTools.ReadFile,new {path="p2.txt"})),
            Use((ProjectTools.ReadFile,new {path="p3.txt"})),
            Use((ProjectTools.ReadFile,new {path="p4.txt"})),
            Use((ProjectTools.ReadFile,new {path="p5.txt"})),
            // Step 7: inspect shortened Step 1 message -> still contains ArtifactId -> call read_tool_output!
            turn=>
            {
                var firstTool=turn.Messages.First(m=>m.Role=="tool").Content;
                Assert.Contains("已省略",firstTool);
                Assert.Contains("read_tool_output",firstTool);
                var m=Regex.Match(firstTool,@"([0-9a-f]{32})");
                Assert.True(m.Success,firstTool);
                artId=m.Groups[1].Value;
                return new("",[new ToolCall("r-back",ProjectTools.ReadToolOutput,
                    JsonSerializer.Serialize(new {artifactId=artId,pattern="SECRET_MIDDLE_TOKEN_777"}))],new(1,1));
            },
            turn=>
            {
                var recovered=turn.Messages.Last(m=>m.Role=="tool").Content;
                Assert.Contains("SECRET_MIDDLE_TOKEN_777",recovered);
                return new("已从省略后的产物编号成功回读。",[],new(1,1));
            });

        await using var t=new TestSession([new PracticeModel(),model]);
        var project=Path.Combine(t.Root,"work");
        Directory.CreateDirectory(project);
        for (int i=1;i<=5;i++) File.WriteAllText(Path.Combine(project,$"p{i}.txt"),$"PAD{i}_"+new string('P',6500));

        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Call("project",new {session=t.Id,expected=t.Seq,root=project},true);
        t.Call("access",new {session=t.Id,expected=t.Seq,mode="full"},true);
        t.Route("helper",[]);

        t.Send("压缩后仍通过产物编号回读");
        var end=await t.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        Assert.NotNull(artId);
    }

    [Fact]
    public void ToolOutputSliceRefusesUnsupportedRegexAndKeepsTheSingleReadCap()
    {
        const string id="0123456789abcdef0123456789abcdef";
        var text="first\n"+new string('x',3_000_000)+"\nerror: boom\nlast";
        // NonBacktracking refuses lookarounds and backreferences: a failed tool result, not an exception.
        foreach (var bad in new[]{"(?=err)","(\\w)\\1"})
        {
            var refused=ProjectTools.FormatToolOutputSlice(id,text,new(id,Pattern:bad));
            Assert.True(refused.Failed,bad);
        }
        // One huge line is clipped, so a single read stays within 32 KiB.
        var slice=ProjectTools.FormatToolOutputSlice(id,text,new(id,Offset:1,Limit:4));
        Assert.True(slice.Text.Length<=ProjectTools.MaxOutput+200,slice.Text.Length.ToString());
        Assert.Contains("已截断",slice.Text);
        Assert.Contains("error: boom",slice.Text);
        // A long matching line is reported as a match, clipped, never as "no match".
        var hit=ProjectTools.FormatToolOutputSlice(id,text,new(id,Pattern:"^x+$"));
        Assert.False(hit.Failed);
        Assert.Contains("命中 1 处",hit.Brief);
        Assert.True(hit.Text.Length<=ProjectTools.MaxOutput+200);
    }

    [Fact]
    public void HugeOmittedCountsSaturateInsteadOfOverflowing()
    {
        var root=Path.Combine(Path.GetTempPath(),"longe-cmdart-"+Wire.Id());
        try
        {
            var store=new ArtifactStore(root,"owner");
            var convo=new Conversation(Wire.Id());
            var (art,paused)=store.MaterializeCommandOutput(convo,AccessGrant.Empty("ws","helper"),"1/1/a/0/c","yes",
                new string('y',40_000),3L*1024*1024*1024,2L*1024*1024*1024);
            Assert.False(paused);
            Assert.Equal(int.MaxValue,art!.OmittedBytes);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root,true); }
    }
}
