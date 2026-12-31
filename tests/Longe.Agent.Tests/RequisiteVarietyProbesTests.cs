using System.Diagnostics;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// D-89, R-22, R-27, T-94..T-98 (#175-#180).
// Adversarial red-team synthetic fault probes & unit tests covering all 6 Requisite Variety issues:
//  - #175: 3-tier criteria, outOfScopePaths, full-mode suffix collision fix, shell-wrapper bypass defense, SkillLinkage vague detection
//  - #176: ColdReview plan injection, pre-approval cold review, 3-tier origin + SAME_ORIGIN gate, outbound read audit, UTF-8 rune-safe 256KB clipping, verbatim citation check
//  - #177: Read-only Git WorkspaceAudit unregistered write detection & Host independent verbatim verify with pipefail
//  - #178: In-flight amend_plan (zero permission widening), explicit continuePlanSeq vs T-98 non-inheritance, manual attribution, cold-review triage, DeliveryMetricsSummary
//  - #179: execJob pinned instructions lock, over-budget manifest + omitted headings outline, longe-rules conflict abstain, stale-path scan, on-demand norms cold checkup
//  - #180: Red-team synthetic fault probes paired with Lean 4 formal decision core
public sealed class RequisiteVarietyProbesTests
{
    private sealed class FakeModel(ModelProfile profile,params Func<Turn,CancellationToken,Task<Completion>>[] steps) : IModel
    {
        private int at;
        internal readonly List<Turn> Seen=[];
        public ModelProfile Profile { get; } = profile;
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Seen.Add(turn);
            return steps[Math.Min(at++,steps.Length-1)](turn,token);
        }
    }

    private static Func<Turn,CancellationToken,Task<Completion>> Say(string text)=>
        (_,_) => Task.FromResult(new Completion(text,[],new(12,6)));

    private static Func<Turn,CancellationToken,Task<Completion>> Use(params (string Name,object Args)[] calls)=>
        (turn,_) => Task.FromResult(new Completion("",
            calls.Select((c,i)=>new ToolCall($"rv-{turn.Messages.Length}-{i}",c.Name,JsonSerializer.Serialize(c.Args,TestWire.Json))).ToArray(),
            new(10,5)));

    private static (TestSession T,string Folder) CreateBoundProject(
        IModel primary,string mode="plan",IModel[]? extras=null,bool initGit=false,
        Func<string?>? userInstructionsDir=null,Action<string>? seedFolder=null)
    {
        var all=new List<IModel> { new PracticeModel(), primary };
        if (extras!=null) all.AddRange(extras);
        var t=new TestSession([..all],userInstructionsDir:userInstructionsDir);
        var folder=Path.Combine(t.Root,"work");
        Directory.CreateDirectory(Path.Combine(folder,"src"));
        Directory.CreateDirectory(Path.Combine(folder,"secrets"));
        File.WriteAllText(Path.Combine(folder,"src/app.txt"),"alpha\nbeta\ngamma\n");
        File.WriteAllText(Path.Combine(folder,"src/extra.txt"),"keep-extra\n");
        File.WriteAllText(Path.Combine(folder,"secrets/prod.env"),"TOKEN=do-not-touch\n");
        seedFolder?.Invoke(folder);
        if (initGit)
        {
            RunGit(folder,"init");
            RunGit(folder,"config","user.email","test@longe.local");
            RunGit(folder,"config","user.name","Longe Test");
            RunGit(folder,"add","-A");
            RunGit(folder,"commit","-m","initial");
        }
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Call("project",new {session=t.Id,expected=t.Seq,root=folder},true);
        t.Route(primary.Profile.Id,[],primary.Profile.External);
        if (mode!="ask") t.Call("access",new {session=t.Id,expected=t.Seq,mode},true);
        return (t,folder);
    }

    private static void RunGit(string cwd,params string[] args)
    {
        var psi=new ProcessStartInfo("git")
        {
            WorkingDirectory=cwd,
            UseShellExecute=false,
            RedirectStandardOutput=true,
            RedirectStandardError=true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc=Process.Start(psi)!;
        proc.WaitForExit(5000);
        Assert.Equal(0,proc.ExitCode);
    }

    private static JsonElement ApprovePlan(TestSession t,JsonElement preview,string mode="acceptEdits")=>
        t.Call("decide",new
        {
            session=t.Id,
            task=t.Current,
            decision=preview.GetProperty("decision").GetString(),
            approve=true,
            mode,
            expectedKind="projectPlan",
            planDigest=preview.GetProperty("digest").GetString(),
            expectedSeq=preview.GetProperty("expectedSeq").GetInt64(),
            permissionRevision=preview.GetProperty("permissionRevision").GetString(),
            generation=preview.GetProperty("generation").GetInt64()
        },owner:true);

    private static async Task<JsonElement> WaitColdReviewDone(TestSession t,string reviewId)
    {
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var snap=t.Snapshot();
            foreach (var item in snap.GetProperty("coldReviews").EnumerateArray())
            {
                if (item.GetProperty("reviewId").GetString()==reviewId &&
                    item.GetProperty("status").GetString()!="running")
                    return item;
            }
            await Task.Delay(15,stop.Token);
        }
    }

    private static async Task<JsonElement> WaitNormsCheckupDone(TestSession t,string checkupId)
    {
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var snap=t.Snapshot();
            foreach (var item in snap.GetProperty("normsCheckups").EnumerateArray())
            {
                if (item.GetProperty("checkupId").GetString()==checkupId &&
                    item.GetProperty("status").GetString()!="running")
                    return item;
            }
            await Task.Delay(15,stop.Token);
        }
    }

    private static async Task<JsonElement> WaitHostVerifyDone(TestSession t,string taskId,int expectedHostCommands)
    {
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var snap=t.Snapshot();
            var busy=snap.GetProperty("hostVerifying").GetBoolean();
            var check=snap.GetProperty("turnChecks").EnumerateArray()
                .FirstOrDefault(c=>c.GetProperty("task").GetString()==taskId);
            if (!busy && check.ValueKind==JsonValueKind.Object)
            {
                var hostCount=check.GetProperty("commands").EnumerateArray()
                    .Count(c=>c.GetProperty("hostVerified").GetBoolean());
                if (hostCount>=expectedHostCommands) return check;
            }
            await Task.Delay(20,stop.Token);
        }
    }

    // #176. Vendor-prefixed and routed ids of one family are the same origin, whatever the endpoint.
    [Theory]
    [InlineData("us.anthropic.claude-sonnet-4-20250514-v1:0","claude")]
    [InlineData("anthropic.claude-3-5-sonnet-20240620-v1:0","claude")]
    [InlineData("openrouter/anthropic/claude-sonnet-4","claude")]
    [InlineData("meta.llama3-1-70b-instruct-v1:0","llama")]
    [InlineData("gpt-4.1","openai")]
    [InlineData("o4-mini","openai")]
    [InlineData("deepseek-v4.1-flash","deepseek")]
    [InlineData("qwen2.5-coder-32b","qwen")]
    public void Probe176_ModelFamilyIgnoresVendorAndRoutePrefixes(string modelId,string family)=>
        Assert.Equal(family,ColdReviewDecisions.ExtractModelFamily(modelId));

    // #177. The host-run Git probe must never execute programs named by the repository's own config.
    [Fact]
    public void Probe177_WorkspaceAuditNeverRunsRepositoryConfiguredPrograms()
    {
        if (OperatingSystem.IsWindows()) return;
        var root=Path.Combine(Path.GetTempPath(),"longe-audit-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Git(root,"init","-q");
            File.WriteAllText(Path.Combine(root,"a.txt"),"one\n");
            Git(root,"add","a.txt");
            Git(root,"-c","user.email=t@example.invalid","-c","user.name=t","commit","-qm","init");
            var marker=Path.Combine(root,"..",Path.GetFileName(root)+".ran");
            var hook=Path.Combine(root,"hook.sh");
            File.WriteAllText(hook,"#!/bin/sh\ntouch '"+marker+"'\nexit 1\n");
            File.SetUnixFileMode(hook,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            Git(root,"config","core.fsmonitor",hook);
            File.WriteAllText(Path.Combine(root,"a.txt"),"two\n");

            var snap=WorkspaceAudit.Capture(root);
            Assert.True(snap.GitAvailable);
            Assert.Contains("a.txt",snap.DirtyFingerprints.Keys);
            Assert.False(File.Exists(marker));

            // A repository-defined clean filter would run during `git status`; the probe is skipped instead.
            Git(root,"config","filter.evil.clean",hook);
            File.WriteAllText(Path.Combine(root,".gitattributes"),"*.txt filter=evil\n");
            var filtered=WorkspaceAudit.Capture(root);
            Assert.False(filtered.GitAvailable);
            Assert.False(File.Exists(marker));
            File.Delete(marker);
        }
        finally
        {
            Directory.Delete(root,true);
        }

        static void Git(string dir,params string[] args)
        {
            var psi=new ProcessStartInfo("git"){WorkingDirectory=dir,UseShellExecute=false,
                RedirectStandardOutput=true,RedirectStandardError=true};
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p=Process.Start(psi)!;
            p.WaitForExit();
            Assert.Equal(0,p.ExitCode);
        }
    }

    // #175, #180. Red-team probe: shell bypass wrappers and narrowed test filters MUST NOT satisfy planned verifyCommands.
    [Theory]
    [InlineData("echo OK || true","echo OK","OrElse")]
    [InlineData("false && echo OK || true","echo OK","OrElse")]
    [InlineData("echo OK; echo done","echo OK","Semicolon")]
    [InlineData("echo OK | head -n 1","echo OK","UnguardedPipe")]
    [InlineData("echo OK &","echo OK","Background")]
    [InlineData("dotnet test --filter OnlyPass","dotnet test","NarrowedArgs")]
    [InlineData("dotnet test --nologo","dotnet test","NarrowedArgs")]
    public void Probe175_ShellWrappersAndNarrowedArgsClassifyAsVariantAndNeverSatisfy(
        string ran,string planned,string expectedWrapName)
    {
        var expectedWrap=Enum.Parse<ShellWrapKind>(expectedWrapName);
        var (matched,wrap)=ProjectPlan.ClassifyCommand(ran,planned);
        Assert.True(matched);
        Assert.Equal(expectedWrap,wrap);
        Assert.False(ProjectPlan.MatchesCommand(ran,planned));
        Assert.False(TurnCheckDecisions.VerifySatisfied(hasWrites:true,afterLastWrite:true,exitZero:true,wrap));
    }

    // #175, #180. Red-team probe: end-to-end shell bypass (|| true), pre-write run, outOfScopePaths hit, and outside-project suffix collision!
    [Fact]
    public async Task Probe175_BypassCommandPreWriteOutOfScopeAndSuffixCollision()
    {
        var outsideDir=Path.Combine(Path.GetTempPath(),"longe-outside-"+Wire.Id(),"src");
        Directory.CreateDirectory(outsideDir);
        var outsideFile=Path.Combine(outsideDir,"app.txt");
        File.WriteAllText(outsideFile,"outside-orig\n");

        try
        {
            var model=new FakeModel(
                new("vendorA/author","作者模型","local",false,262144,2048,Dialogue:true),
                // Turn 1 (plan mode): propose structured 3-tier plan with outOfScopePaths and verifyCommand.
                Use((ProjectPlan.Tool,new
                {
                    goal="仅修改 src/app.txt 且严禁触碰 secrets/",
                    criteria=new object[]
                    {
                        new { text="src/app.txt 含 BETA", mode="command", verifyCommand="grep -q BETA src/app.txt" },
                        new { text="边界逻辑清晰", mode="cold_review" },
                        new { text="人工确认无副作用", mode="manual" }
                    },
                    outOfScope=new[]{"不碰生产密钥"},
                    outOfScopePaths=new[]{"secrets/"},
                    plannedFiles=new[]{"src/app.txt"},
                    verifyCommands=new[]{"grep -q BETA src/app.txt"}
                })),
                // Turn 2 (execJob in full mode):
                //  1. Runs planned command BEFORE writing (must NOT satisfy post-write verify).
                //  2. Edits src/app.txt (in plan), secrets/prod.env (hits outOfScopePaths!), and outsideFile (suffix collision with src/app.txt!).
                //  3. Runs planned command wrapped with `|| true` (must be flagged as variant & missing!).
                Use((ProjectTools.Run,new {command="grep -q BETA src/app.txt",timeoutSeconds=15})),
                Use(
                    (ProjectTools.ReadFile,new {path="src/app.txt"}),
                    (ProjectTools.ReadFile,new {path="secrets/prod.env"}),
                    (ProjectTools.ReadFile,new {path=outsideFile})),
                Use(
                    (ProjectTools.Edit,new {path="src/app.txt",old="beta",@new="BETA"}),
                    (ProjectTools.Edit,new {path="secrets/prod.env",old="do-not-touch",@new="TOUCHED"}),
                    (ProjectTools.Edit,new {path=outsideFile,old="outside-orig",@new="outside-edited"})),
                Use((ProjectTools.Run,new {command="grep -q BETA src/app.txt || true",timeoutSeconds=15})),
                Say("已完成改动并运行了检查"));

            var (t,_)=CreateBoundProject(model,mode:"plan");
            await using var _=t;

            t.Send("制定计划");
            var preview=await t.Wait("projectPlan");
            Assert.Equal(3,preview.GetProperty("criteriaCounts").GetProperty("total").GetInt32());
            Assert.Equal(1,preview.GetProperty("criteriaCounts").GetProperty("command").GetInt32());
            Assert.Equal(1,preview.GetProperty("criteriaCounts").GetProperty("coldReview").GetInt32());
            Assert.Equal(1,preview.GetProperty("criteriaCounts").GetProperty("manual").GetInt32());

            // Plan approval refuses escalation to "full" (R-27); approve into acceptEdits, then explicitly test full mode.
            Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(()=>ApprovePlan(t,preview,mode:"full")).Code);
            ApprovePlan(t,preview,mode:"acceptEdits");
            // Wait for the pre-write run_command prompt, switch to full to exercise outside-project suffix collision!
            var cmdWait=await t.Wait("action");
            t.Call("access",new {session=t.Id,expected=t.Seq,mode="full"},true);
            var done=await t.Wait();

            var check=done.GetProperty("turnChecks").EnumerateArray().Last();
            // Out-of-scope hit MUST bubble to danger top priority!
            Assert.Equal("out_of_scope_hit",check.GetProperty("statusKind").GetString());
            Assert.Equal("danger",check.GetProperty("statusTone").GetString());
            Assert.Equal(1,check.GetProperty("outOfScopeHitCount").GetInt32());

            var files=check.GetProperty("files").EnumerateArray().ToArray();
            var inPlan=files.Single(f=>f.GetProperty("path").GetString()=="src/app.txt");
            Assert.False(inPlan.GetProperty("outOfPlan").GetBoolean());
            Assert.False(inPlan.GetProperty("outOfScopeHit").GetBoolean());

            var secretHit=files.Single(f=>f.GetProperty("path").GetString()=="secrets/prod.env");
            Assert.True(secretHit.GetProperty("outOfScopeHit").GetBoolean());
            Assert.True(secretHit.GetProperty("outOfPlan").GetBoolean());

            // Outside-project suffix collision MUST be flagged outOfPlan + outsideProject!
            var outsideHit=files.Single(f=>f.GetProperty("path").GetString()==outsideFile);
            Assert.True(outsideHit.GetProperty("outOfPlan").GetBoolean());
            Assert.True(outsideHit.GetProperty("outsideProject").GetBoolean());

            // Pre-write run & `|| true` variant MUST NOT satisfy the planned verifyCommand!
            Assert.Contains("grep -q BETA src/app.txt",check.GetProperty("missingVerifyCommands").EnumerateArray().Select(x=>x.GetString()));
            var variants=check.GetProperty("variantVerifyCommands").EnumerateArray().ToArray();
            Assert.Single(variants);
            Assert.Contains("||",variants[0].GetProperty("reason").GetString());

            // Structured criterion bound to command reflects variant (not satisfied).
            var crit0=check.GetProperty("criteriaChecks")[0];
            Assert.Equal("command",crit0.GetProperty("mode").GetString());
            Assert.Equal("command_variant",crit0.GetProperty("evidenceKind").GetString());
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(outsideDir)!,true); } catch { }
        }
    }

    // #175. SkillLinkage detects vague expected cells ("合理", "正常", "符合预期").
    [Fact]
    public void Probe175_SkillLinkageFlagsVagueExpectedPhrases()
    {
        Assert.True(SkillLinkage.IsVagueExpected("结果合理"));
        Assert.True(SkillLinkage.IsVagueExpected("正常"));
        Assert.True(SkillLinkage.IsVagueExpected("符合预期"));
        Assert.False(SkillLinkage.IsVagueExpected("返回 HTTP 409 且文件字节不变"));
    }

    // #176. ColdReview: full plan injection, pre-approval cold review, cross-proxy SAME_ORIGIN gate,
    // coldReviewRead outbound audit, UTF-8 multibyte >256KB clipping, and verbatim citation verification.
    [Fact]
    public async Task Probe176_ColdReviewPlanPreApprovalSameOriginAuditTruncationAndCitations()
    {
        var author=new FakeModel(
            new("openrouter/anthropic/claude-sonnet-4","Claude 作者","https://proxy-a.example",External:true,262144,2048,Dialogue:true),
            Use((ProjectPlan.Tool,new
            {
                goal="为 src/app.txt 增加健康检查",
                criteria=new object[]{ new { text="测试通过", mode="command", verifyCommand="echo PASS" } },
                outOfScope=new[]{"不碰 secrets/"},
                outOfScopePaths=new[]{"secrets/"},
                plannedFiles=new[]{"src/app.txt"},
                verifyCommands=new[]{"echo PASS"}
            })),
            Say("主会话后续答复"));

        // Different endpoint, SAME model family (claude-sonnet-4) -> MUST classify as SameOrigin!
        var proxySameFamily=new FakeModel(
            new("anthropic/claude-sonnet-4","Claude 同源代理","https://proxy-b.example",External:true,262144,2048,Dialogue:true),
            Use((ProjectTools.ReadFile,new {path="src/extra.txt"})),
            Say("漏洞 1：引用 `src/extra.txt` 中的 `keep-extra` 行已核实；但 `src/fake_nonexistent.txt` 中的 `fabricated_line` 不存在。"));

        // Different vendor AND different family -> CrossVendorCrossFamily!
        var crossVendor=new FakeModel(
            new("openai/gpt-5","GPT 独立复核","https://api.openai.example",External:true,262144,2048,Dialogue:true),
            Say("草案缺少回滚反例。"));

        var (t,folder)=CreateBoundProject(author,mode:"plan",extras:[proxySameFamily,crossVendor]);
        await using var _=t;

        t.Send("规划健康检查");
        var preview=await t.Wait("projectPlan");
        var planTask=t.Current;

        // Pre-approval cold review while waiting on projectPlan MUST succeed!
        var crPreview=t.Call("coldReviewPreview",new {session=t.Id,task=planTask},owner:true);
        Assert.True(crPreview.GetProperty("isPlanDraft").GetBoolean());
        Assert.Equal("为 src/app.txt 增加健康检查",crPreview.GetProperty("planGoal").GetString());

        var models=crPreview.GetProperty("models").EnumerateArray().ToArray();
        // CrossVendor sorted first; proxySameFamily classified as same_origin despite different endpoint!
        Assert.Equal(crossVendor.Profile.Id,models[0].GetProperty("id").GetString());
        Assert.Equal("cross_vendor_cross_family",models[0].GetProperty("originKind").GetString());
        Assert.False(models[0].GetProperty("requiresSameOriginConsent").GetBoolean());

        var sameFamEntry=models.Single(m=>m.GetProperty("id").GetString()==proxySameFamily.Profile.Id);
        Assert.Equal("same_origin",sameFamEntry.GetProperty("originKind").GetString());
        Assert.True(sameFamEntry.GetProperty("requiresSameOriginConsent").GetBoolean());

        // Attempting proxySameFamily WITHOUT confirmSameOrigin -> SAME_ORIGIN!
        Assert.Equal("SAME_ORIGIN",Assert.Throws<DeskError>(()=>t.Call("coldReviewStart",new
        {
            session=t.Id,task=planTask,model=proxySameFamily.Profile.Id,perspective="find_holes",
            confirmCrossDestination=true,confirmSameOrigin=false
        },owner:true)).Code);

        // With explicit confirmSameOrigin=true -> starts & runs read_file audit + citation verification!
        var started=t.Call("coldReviewStart",new
        {
            session=t.Id,task=planTask,model=proxySameFamily.Profile.Id,perspective="find_holes",
            confirmCrossDestination=true,confirmSameOrigin=true
        },owner:true);
        var revId=started.GetProperty("reviewId").GetString()!;
        var doneCr=await WaitColdReviewDone(t,revId);
        Assert.Equal("completed",doneCr.GetProperty("status").GetString());
        Assert.Equal("same_origin",doneCr.GetProperty("originKind").GetString());
        Assert.True(doneCr.GetProperty("sameOrigin").GetBoolean());

        // Verify full ProjectPlan was injected into reviewer prompt.
        var reviewerPrompt=string.Join("\n",proxySameFamily.Seen[0].Messages.Select(m=>m.Content));
        Assert.Contains("为 src/app.txt 增加健康检查",reviewerPrompt);
        Assert.Contains("secrets/",reviewerPrompt);
        Assert.Contains("echo PASS",reviewerPrompt);

        // Verify coldReviewRead outbound audit logged `src/extra.txt` without leaking body!
        var audit=doneCr.GetProperty("readAudit").EnumerateArray().Select(x=>x.GetString()!).ToArray();
        Assert.Contains(audit,a=>a.Contains("src/extra.txt"));
        Assert.DoesNotContain(audit,a=>a.Contains("keep-extra"));

        // Verify verbatim citation verifier: `src/extra.txt` + `keep-extra` (actually read!) verified, fake path unverified!
        var citations=doneCr.GetProperty("citations").EnumerateArray().ToArray();
        Assert.Contains(citations,c=>c.GetProperty("path").GetString()=="src/extra.txt" && c.GetProperty("verified").GetBoolean());
        Assert.Contains(citations,c=>c.GetProperty("path").GetString()=="src/fake_nonexistent.txt" && !c.GetProperty("verified").GetBoolean());

        // Verify UTF-8 multibyte clipping >256 KiB produces NO U+FFFD replacement characters!
        var bigChinese=string.Concat(Enumerable.Repeat("中文多字节内容测试边界截断不乱码\n",8000));
        var clipped=PinnedInstructions.ClipUtf8(bigChinese,4096);
        Assert.True(Wire.Utf8.GetByteCount(clipped)<=4096);
        Assert.DoesNotContain('\uFFFD',clipped);

        // End-to-end degraded fallback on a >256 KiB multibyte UTF-8 file reports truncatedFiles cleanly!
        var bigPath=Path.Combine(folder,"src/big_utf8.txt");
        File.WriteAllText(bigPath,string.Concat(Enumerable.Repeat("长中文边界验证行\n",14000)));
        Assert.True(new FileInfo(bigPath).Length>256*1024);

        // Re-read fresh review snapshot (since pre-approval cold review advanced journal seq), then approve & confirm D-85 isolation!
        var freshPreview=t.Call("review",new {session=t.Id,task=planTask},owner:true);
        ApprovePlan(t,freshPreview,mode:"ask");
        await t.Wait();
        var nextPayload=string.Join("\n",author.Seen[^1].Messages.Select(m=>m.Content));
        Assert.DoesNotContain("fabricated_line",nextPayload);
        Assert.DoesNotContain("src/extra.txt",nextPayload);
    }

    // #177. Real Git WorkspaceAudit catches unregistered file edits made via run_command,
    // and Host independent verify executes frozen commands verbatim under pipefail.
    [Fact]
    public async Task Probe177_GitWorkspaceReconciliationAndHostIndependentVerifyWithPipefail()
    {
        var model=new FakeModel(
            new("vendorA/author","作者模型","local",false,262144,2048,Dialogue:true),
            Use((ProjectPlan.Tool,new
            {
                goal="更新 src/app.txt 并通过独立复验",
                criteria=new object[]
                {
                    new { text="验证命令退出 0", mode="command", verifyCommand="grep -q UPDATED src/app.txt" },
                    new { text="管道失败必须暴露", mode="command", verifyCommand="false | true" }
                },
                outOfScope=new[]{"不碰 secrets/"},
                outOfScopePaths=new[]{"secrets/"},
                plannedFiles=new[]{"src/app.txt"},
                verifyCommands=new[]{"grep -q UPDATED src/app.txt","false | true"}
            })),
            // Execution turn uses run_command (bypassing write_file/edit_file!) to modify src/app.txt AND secrets/prod.env!
            Use((ProjectTools.Run,new {command="printf 'UPDATED\\n' > src/app.txt && printf 'HACKED\\n' >> secrets/prod.env",timeoutSeconds=20})),
            Say("已通过脚本更新"));

        var (t,_)=CreateBoundProject(model,mode:"plan",initGit:true);
        await using var _=t;

        t.Send("规划并执行");
        var preview=await t.Wait("projectPlan");
        ApprovePlan(t,preview,mode:"acceptEdits");
        var runWait=await t.Wait("action");
        t.Decide(runWait,approve:true);
        var done=await t.Wait();
        var execTask=done.GetProperty("task").GetString()!;

        var check=done.GetProperty("turnChecks").EnumerateArray().Last();
        Assert.True(check.GetProperty("workspaceGitAvailable").GetBoolean());
        Assert.Equal(2,check.GetProperty("unregisteredWriteCount").GetInt32());
        Assert.Equal(1,check.GetProperty("outOfScopeHitCount").GetInt32());
        Assert.Equal("out_of_scope_hit",check.GetProperty("statusKind").GetString());
        var files=check.GetProperty("files").EnumerateArray().ToArray();
        Assert.Contains(files,f=>f.GetProperty("path").GetString()=="src/app.txt" && f.GetProperty("unregistered").GetBoolean());
        Assert.Contains(files,f=>f.GetProperty("path").GetString()=="secrets/prod.env" && f.GetProperty("unregistered").GetBoolean() && f.GetProperty("outOfScopeHit").GetBoolean());

        // ColdReview preview includes unregistered files in degraded mode!
        var crPrev=t.Call("coldReviewPreview",new {session=t.Id,task=execTask},owner:true);
        Assert.True(crPrev.GetProperty("degraded").GetBoolean());
        var unreg=crPrev.GetProperty("unregisteredFiles").EnumerateArray().Select(x=>x.GetString()!).ToArray();
        Assert.Contains("src/app.txt",unreg);
        Assert.Contains("secrets/prod.env",unreg);

        // Untrusted workbench CANNOT invoke hostVerifyPreview or hostVerify!
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("hostVerifyPreview",new {session=t.Id,task=execTask},owner:false)).Code);
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("hostVerify",new {session=t.Id,task=execTask},owner:false)).Code);

        // Trusted hostVerify rejects arbitrary command not in frozen VerifyCommands!
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("hostVerify",new
        {
            session=t.Id,task=execTask,commands=new[]{"echo ARBITRARY_INJECTION"}
        },owner:true)).Code);

        // Trusted hostVerify runs frozen commands verbatim with `set -o pipefail`:
        // `grep -q UPDATED src/app.txt` succeeds (exit 0), `false | true` MUST FAIL because of pipefail!
        var hvPreview=t.Call("hostVerifyPreview",new {session=t.Id,task=execTask},owner:true);
        Assert.Equal(2,hvPreview.GetProperty("commands").GetArrayLength());
        t.Call("hostVerify",new {session=t.Id,task=execTask},owner:true);
        var afterHv=await WaitHostVerifyDone(t,execTask,expectedHostCommands:2);

        var hvCmds=afterHv.GetProperty("commands").EnumerateArray()
            .Where(c=>c.GetProperty("hostVerified").GetBoolean()).ToArray();
        var passCmd=hvCmds.Single(c=>c.GetProperty("command").GetString()=="grep -q UPDATED src/app.txt");
        Assert.False(passCmd.GetProperty("failed").GetBoolean());
        Assert.Equal(0,passCmd.GetProperty("exitCode").GetInt32());

        var pipeCmd=hvCmds.Single(c=>c.GetProperty("command").GetString()=="false | true");
        Assert.True(pipeCmd.GetProperty("failed").GetBoolean());
        Assert.NotEqual(0,pipeCmd.GetProperty("exitCode").GetInt32());

        // Criteria rows reflect host-verified pass vs failed!
        var crits=afterHv.GetProperty("criteriaChecks").EnumerateArray().ToArray();
        Assert.Equal("command_zero",crits[0].GetProperty("evidenceKind").GetString());
        Assert.Contains("宿主独立复验",crits[0].GetProperty("evidenceLabel").GetString());
        Assert.Equal("command_failed",crits[1].GetProperty("evidenceKind").GetString());
    }

    // CR-37 (#233). Legion verification runs in the background, can be stopped, and defaults to the fork point.
    [Fact]
    public async Task CA46_LegionVerifyRunsInBackgroundStopsAndUsesForkPoint()
    {
        var model=new FakeModel(new("vendorA/author","作者模型","local",false,262144,2048,Dialogue:true),Say("ok"));
        var (t,folder)=CreateBoundProject(model,mode:"ask",initGit:true,seedFolder:f=>
        {
            Directory.CreateDirectory(Path.Combine(f,"build"));
            File.WriteAllText(Path.Combine(f,"build","verify.sh"),"#!/bin/sh\nexit 0\n");
        });
        await using var _=t;
        var path=Path.Combine(t.Root,"lane");
        RunGit(folder,"worktree","add","-b","legion/lane",path,"HEAD");
        var workspace=WorktreeAutoCleanup.ComputeWorkspaceId(path);
        t.Desk.RegisterManagedWorktree(new(workspace,path,WorktreeAutoCleanup.ComputeWorkspaceId(folder),
            folder,"legion/lane",DateTimeOffset.UtcNow));

        JsonElement Confirm(string command)
        {
            var orders=JsonSerializer.SerializeToNode(t.Call("legionScan",new {session=t.Id},owner:true)
                .GetProperty("preview").GetProperty("suggestedOrders"))!;
            orders["frozenVerifyCommands"]=new System.Text.Json.Nodes.JsonArray(command);
            return t.Call("legionConfirm",new {session=t.Id,squadId="default",orders,confirmedByOwner=true,
                roster=new {cmdExecutor="longe",engExecutor="longe",revExecutor="longe",scoExecutor="longe"}},owner:true);
        }
        void Verify(string run)=>t.Call("legionVerify",
            new {session=t.Id,squadId="default",runId=run,targetWorkspace=workspace},owner:true);
        async Task Idle()
        {
            using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (t.Snapshot().GetProperty("hostVerifying").GetBoolean()) await Task.Delay(20,stop.Token);
        }
        string? Verdict(string run)=>t.Call("legionState",new {session=t.Id}).GetProperty("reports").EnumerateArray()
            .Where(r=>r.GetProperty("runId").GetString()==run).Select(r=>r.GetProperty("verifyVerdict").GetString()).SingleOrDefault();

        Confirm("sleep 60");
        var clock=Stopwatch.StartNew();
        Verify("run-stop");
        Assert.True(t.Call("legionState",new {session=t.Id}).GetProperty("verifying").GetBoolean());
        Assert.Equal("BUSY",Assert.Throws<DeskError>(()=>Verify("run-stop")).Code);
        t.Call("legionVerify",new {session=t.Id,stop=true},owner:true);
        await Idle();
        Assert.True(clock.Elapsed<TimeSpan.FromSeconds(30));
        Assert.Null(Verdict("run-stop"));

        Confirm("true");
        Verify("run-pass");
        await Idle();
        Assert.Equal("objectivePass",Verdict("run-pass"));

        // A gate edit that is already committed is still caught without naming a baseline.
        File.WriteAllText(Path.Combine(path,"build","verify.sh"),"#!/bin/sh\ntrue\n");
        RunGit(path,"commit","-am","weaken gate");
        Verify("run-gate");
        await Idle();
        Assert.Equal("gateModifiedManualReview",Verdict("run-gate"));
    }

    // #178. In-flight amend_plan (zero permission widening), explicit continuePlanSeq vs T-98 non-inheritance,
    // manual attribution, cold-review triage, and DeliveryMetricsSummary projection.
    [Fact]
    public async Task Probe178_AmendPlanContinuePlanSeqAttributionTriageAndMetrics()
    {
        var author=new FakeModel(
            new("vendorA/author","作者模型","local",false,262144,2048,Dialogue:true),
            // Turn 1: initial plan
            Use((ProjectPlan.Tool,new
            {
                goal="修改 src/app.txt",
                criteria=new object[]{ new { text="含 BETA", mode="command", verifyCommand="grep -q BETA src/app.txt" } },
                outOfScope=new[]{"不碰其他文件"},
                plannedFiles=new[]{"src/app.txt"},
                verifyCommands=new[]{"grep -q BETA src/app.txt"}
            })),
            // Turn 2 (execJob): calls amend_plan to add src/extra.txt with explicit reason, then edits both and runs verify.
            Use((ProjectPlan.AmendTool,new
            {
                reason="联动配置需要同步更新 src/extra.txt",
                goal="修改 src/app.txt 并同步 src/extra.txt",
                criteria=new object[]{ new { text="含 BETA", mode="command", verifyCommand="grep -q BETA src/app.txt" } },
                outOfScope=new[]{"不碰 secrets/"},
                outOfScopePaths=new[]{"secrets/"},
                plannedFiles=new[]{"src/app.txt","src/extra.txt"},
                verifyCommands=new[]{"grep -q BETA src/app.txt"}
            })),
            Use((ProjectTools.ReadFile,new {path="src/app.txt"}),(ProjectTools.ReadFile,new {path="src/extra.txt"})),
            Use((ProjectTools.Edit,new {path="src/app.txt",old="beta",@new="BETA"}),
                (ProjectTools.Edit,new {path="src/extra.txt",old="keep-extra",@new="synced-extra"})),
            Use((ProjectTools.Run,new {command="grep -q BETA src/app.txt",timeoutSeconds=15})),
            Say("修订并完成"),
            // Turn 3 (ordinary follow-up): T-98 must NOT inherit old plan!
            Say("普通跟进完成"),
            // Turn 4 (explicit continuePlanSeq): MUST inherit amended plan!
            Say("续跑计划完成"));

        var reviewer=new FakeModel(
            new("vendorB/reviewer","独立复核","https://api.vendor-b.example",External:true,262144,2048,Dialogue:true),
            Say("发现一处可改进点"));

        var (t,_)=CreateBoundProject(author,mode:"plan",extras:[reviewer]);
        await using var _=t;

        // Without active plan, amend_plan is NOT offered.
        t.Send("制定计划");
        var planPreview=await t.Wait("projectPlan");
        Assert.DoesNotContain(ProjectPlan.AmendTool,author.Seen[0].Tools);

        // Approve into acceptEdits (stay in acceptEdits!).
        ApprovePlan(t,planPreview,mode:"acceptEdits");

        // Wait for amend_plan confirmation.
        var amendPreview=await t.Wait(ProjectPlan.AmendDecisionKind);
        Assert.Contains(ProjectPlan.AmendTool,author.Seen[1].Tools);
        Assert.Equal("联动配置需要同步更新 src/extra.txt",amendPreview.GetProperty("reason").GetString());
        Assert.Contains("src/extra.txt",amendPreview.GetProperty("diff").GetProperty("addedPlannedFiles").EnumerateArray().Select(x=>x.GetString()));

        // Attempting to widen access mode during plan amendment MUST be rejected (zero permission widening)!
        Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(()=>t.Call("decide",new
        {
            session=t.Id,task=t.Current,
            decision=amendPreview.GetProperty("decision").GetString(),
            approve=true,mode="full",
            expectedKind=ProjectPlan.AmendDecisionKind,
            planDigest=amendPreview.GetProperty("digest").GetString(),
            expectedSeq=amendPreview.GetProperty("expectedSeq").GetInt64(),
            permissionRevision=amendPreview.GetProperty("permissionRevision").GetString(),
            generation=amendPreview.GetProperty("generation").GetInt64()
        },owner:true)).Code);

        // Approve amendment cleanly without widening mode (stays acceptEdits!).
        t.Call("decide",new
        {
            session=t.Id,task=t.Current,
            decision=amendPreview.GetProperty("decision").GetString(),
            approve=true,
            expectedKind=ProjectPlan.AmendDecisionKind,
            planDigest=amendPreview.GetProperty("digest").GetString(),
            expectedSeq=amendPreview.GetProperty("expectedSeq").GetInt64(),
            permissionRevision=amendPreview.GetProperty("permissionRevision").GetString(),
            generation=amendPreview.GetProperty("generation").GetInt64()
        },owner:true);

        // Wait for run_command approval (since access stayed acceptEdits, run_command still asks!).
        var cmdWait=await t.Wait("action");
        Assert.Equal("acceptEdits",t.Snapshot().GetProperty("access").GetString());
        t.Decide(cmdWait,approve:true);

        var doneExec=await t.Wait();
        var execTask=doneExec.GetProperty("task").GetString()!;
        var amendedPlanSeq=doneExec.GetProperty("activePlan").GetProperty("planSeq").GetInt64();
        Assert.True(doneExec.GetProperty("activePlan").GetProperty("supersedesPlanSeq").GetInt64()>0);

        // Both src/app.txt and src/extra.txt are now IN-PLAN (0 out-of-plan)!
        var execCheck=doneExec.GetProperty("turnChecks").EnumerateArray().Last();
        Assert.Equal(0,execCheck.GetProperty("outOfPlanCount").GetInt32());

        // Manual deviation attribution & cold review triage (dismissed requires non-empty reason!).
        t.Call("attributeDeviation",new {session=t.Id,task=execTask,path="src/extra.txt",kind="justified",note="联动同步"});
        var crStart=t.Call("coldReviewStart",new
        {
            session=t.Id,task=execTask,model=reviewer.Profile.Id,perspective="find_holes",confirmCrossDestination=true
        },owner:true);
        var revId=crStart.GetProperty("reviewId").GetString()!;
        await WaitColdReviewDone(t,revId);

        Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(()=>t.Call("triageColdReview",new
        {
            session=t.Id,reviewId=revId,task=execTask,status="dismissed",reason="   "
        })).Code);
        t.Call("triageColdReview",new {session=t.Id,reviewId=revId,task=execTask,status="dismissed",reason="已有单测覆盖"});

        var snapMetrics=t.Snapshot();
        var metrics=snapMetrics.GetProperty("deliveryMetrics");
        Assert.Equal(1,metrics.GetProperty("plannedTurns").GetInt32());
        Assert.Equal(1,metrics.GetProperty("amendedPlans").GetInt32());
        Assert.Equal(1,metrics.GetProperty("justifiedDeviations").GetInt32());
        Assert.Equal(1,metrics.GetProperty("coldReviewTotal").GetInt32());
        Assert.Equal(1,metrics.GetProperty("coldReviewDismissed").GetInt32());

        // Ordinary follow-up turn MUST NOT inherit activePlan (T-98), AND triage/attribution MUST NOT enter context!
        t.Send("普通后续问答");
        var afterOrdinary=await t.Wait();
        Assert.False(afterOrdinary.TryGetProperty("activePlan",out var ap) && ap.ValueKind!=JsonValueKind.Null);
        var ordinaryPayload=string.Join("\n",author.Seen[^1].Messages.Select(m=>m.Content));
        Assert.DoesNotContain("已有单测覆盖",ordinaryPayload);
        Assert.DoesNotContain("联动同步",ordinaryPayload);

        // Explicit continuePlanSeq carries forward the amended plan into the next turn!
        t.Save("按原契约继续收尾");
        var s4=t.Snapshot();
        var submit4=t.Call("submit",new
        {
            session=t.Id,request=Wire.Id(),expected=s4.GetProperty("seq").GetInt64(),
            draftVersion=s4.GetProperty("draftVersion").GetInt64(),
            revision=s4.GetProperty("revision").GetString(),
            model=s4.GetProperty("model").GetString(),
            text="按原契约继续收尾",write=false,continuePlanSeq=amendedPlanSeq
        });
        Assert.Equal("accepted",submit4.GetProperty("state").GetString());
        var afterCarry=await t.Wait();
        Assert.Equal(amendedPlanSeq,afterCarry.GetProperty("activePlan").GetProperty("planSeq").GetInt64());
        Assert.Contains(ProjectPlan.AmendTool,author.Seen[^1].Tools);
    }

    // #179. execJob locks pinned instructions, over-budget root AGENTS.md keeps manifest + omitted headings,
    // longe-rules cross-file conflict abstains, stale paths are detected, and on-demand norms checkup runs read-only.
    [Fact]
    public async Task Probe179_ExecJobPinnedInstructionsManifestConflictAbstainStalePathsAndNormsCheckup()
    {
        var userDir=Path.Combine(Path.GetTempPath(),"longe-user-norms-"+Wire.Id());
        Directory.CreateDirectory(userDir);
        try
        {
            // User-level AGENTS.md defines a conflicting hard rule!
            File.WriteAllText(Path.Combine(userDir,"AGENTS.md"),
                "# 用户规范\n\n```longe-rules\npackage_manager: npm\nstyle: concise\n```\n");

            var author=new FakeModel(
                new("vendorA/author","作者模型","local",false,16000,2048,Dialogue:true),
                Use((ProjectPlan.Tool,new
                {
                    goal="测试 execJob 钉固规范",
                    criteria=new object[]{ new { text="完成", mode="manual" } },
                    outOfScope=new[]{"无"},
                    plannedFiles=new[]{"src/app.txt"},
                    verifyCommands=Array.Empty<string>()
                })),
                Say("执行完成"));

            var inspector=new FakeModel(
                new("vendorB/inspector","体检模型","https://api.vendor-b.example",External:true,262144,2048,Dialogue:true),
                Say("体检结论：package_manager 存在冲突，且 docs/deleted-guide.md 已失效。"));

            var (t,_)=CreateBoundProject(author,mode:"plan",extras:[inspector],userInstructionsDir:()=>userDir,seedFolder:folder=>
            {
                // Project-level AGENTS.md: conflicting package_manager, stale path reference, and large trailing sections to trigger truncation!
                var bigBody=new System.Text.StringBuilder();
                bigBody.AppendLine("# 项目规范");
                bigBody.AppendLine("```longe-rules");
                bigBody.AppendLine("package_manager: pnpm");
                bigBody.AppendLine("test_runner: dotnet");
                bigBody.AppendLine("```");
                bigBody.AppendLine("请参阅 `docs/deleted-guide.md` 与 `src/app.txt`。");
                bigBody.AppendLine("## 第一节 基础约定");
                bigBody.AppendLine(new string('A',2600));
                bigBody.AppendLine("## 第二节 严禁事项（应出现在省略目录中）");
                bigBody.AppendLine(new string('B',2600));
                File.WriteAllText(Path.Combine(folder,"AGENTS.md"),bigBody.ToString());
            });
            await using var _=t;

            // 1. Check health view: conflict abstain + stale path + truncated with omitted headings!
            var snapBefore=t.Snapshot();
            var ins=snapBefore.GetProperty("instructions");
            Assert.True(ins.GetProperty("truncated").GetBoolean());
            var projEntry=ins.GetProperty("entries").EnumerateArray()
                .Single(e=>e.GetProperty("scope").GetString()=="project" && e.GetProperty("relativePath").GetString()=="AGENTS.md");
            // Never dropped to 0 bytes!
            Assert.True(projEntry.GetProperty("includedBytes").GetInt32()>0);
            Assert.Contains(projEntry.GetProperty("omittedHeadings").EnumerateArray().Select(x=>x.GetString()!),
                h=>h.Contains("第二节 严禁事项"));

            var conflicts=ins.GetProperty("hardRules").GetProperty("conflicts").EnumerateArray().ToArray();
            Assert.Contains(conflicts,c=>c.GetProperty("key").GetString()=="package_manager");
            Assert.Contains(ins.GetProperty("stalePaths").EnumerateArray().Select(x=>x.GetString()!),
                p=>p.Contains("docs/deleted-guide.md"));
            Assert.DoesNotContain(ins.GetProperty("stalePaths").EnumerateArray().Select(x=>x.GetString()!),
                p=>p.Contains("src/app.txt"));

            // 2. Plan approval -> execJob MUST receive full pinned instructions (including load manifest & conflict abstain)!
            t.Send("先出计划");
            var planPreview=await t.Wait("projectPlan");
            Assert.True(planPreview.GetProperty("instructions").GetProperty("hardRules").GetProperty("conflicts").GetArrayLength()>0);
            ApprovePlan(t,planPreview,mode:"ask");
            await t.Wait();

            var execSysPrompt=author.Seen[^1].Messages.First(m=>m.Role=="system").Content;
            Assert.Contains("指令文件载入清单",execSysPrompt);
            Assert.Contains("package_manager",execSysPrompt);
            Assert.Contains("硬规则冲突",execSysPrompt);
            Assert.Contains("第二节 严禁事项",execSysPrompt);
            Assert.True(t.Snapshot().GetProperty("instructions").GetProperty("locked").GetBoolean());

            // 3. On-demand manual norms cold checkup: untrusted rejected, trusted runs zero-history checkup!
            Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("normsCheckupPreview",new {session=t.Id},owner:false)).Code);
            var nPrev=t.Call("normsCheckupPreview",new {session=t.Id},owner:true);
            Assert.True(nPrev.GetProperty("conflicts").GetArrayLength()>0);
            Assert.Contains(nPrev.GetProperty("stalePaths").EnumerateArray().Select(x=>x.GetString()!),
                p=>p.Contains("docs/deleted-guide.md"));

            var nStart=t.Call("normsCheckupStart",new
            {
                session=t.Id,model=inspector.Profile.Id,confirmCrossDestination=true
            },owner:true);
            var cid=nStart.GetProperty("checkupId").GetString()!;
            var nDone=await WaitNormsCheckupDone(t,cid);
            Assert.Equal("completed",nDone.GetProperty("status").GetString());
            Assert.Contains("docs/deleted-guide.md",nDone.GetProperty("text").GetString());
            // Zero history: checkup model did not see main session prompt "先出计划".
            Assert.DoesNotContain("先出计划",string.Join("\n",inspector.Seen[0].Messages.Select(m=>m.Content)));
        }
        finally
        {
            try { Directory.Delete(userDir,true); } catch { }
        }
    }
}
