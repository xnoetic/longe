using System.Diagnostics;
using System.Text.Json;
using Longe.Agent;
using Longe.LocalStorage;
using Xunit;

namespace Longe.Agent.Tests;

// Collaboration CR-30..CR-34 · #232 · #228 · #230 · #231 · #71 · #72.
// Lead Coordinator mode comprehensive offline tests.
public sealed class LeadCoordinatorTests : IDisposable
{
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string root;

    public LeadCoordinatorTests()
    {
        root = Path.Combine(Path.GetTempPath(), "longe-lead-tests-" + Wire.Id());
        OwnerOnlyPath.EnsureDirectory(root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }

    private static LeadBrief MakeBrief(
        string goal = "修复模块 A",
        string dest = "longe",
        AccessMode mode = AccessMode.Ask,
        bool isWrite = true,
        string? worktree = null,
        string[]? leasePaths = null) =>
        new(
            Goal: goal,
            AcceptanceCriteria: ["单元测试全部通过"],
            ForbiddenPaths: ["formal/"],
            BudgetCapRequests: 5,
            BudgetCapTokens: 5000,
            SeamInvariants: ["公开错误码保持不变"],
            Destination: dest,
            RequestedAccessMode: mode,
            IsWrite: isWrite,
            WorktreePath: worktree,
            LeasePaths: leasePaths);

    [Fact]
    public void CA38_LeadToolCatalog_PhysicallyExcludesWriteShellAndPush()
    {
        Assert.Equal(5, LeadToolCatalog.AllowedNames.Length);
        Assert.True(LeadToolCatalog.IsAllowedName("decompose"));
        Assert.True(LeadToolCatalog.IsAllowedName("dispatch"));
        Assert.True(LeadToolCatalog.IsAllowedName("read_child_status"));
        Assert.True(LeadToolCatalog.IsAllowedName("follow_up"));
        Assert.True(LeadToolCatalog.IsAllowedName("summarize"));

        Assert.False(LeadToolCatalog.IsAllowedName("write_file"));
        Assert.False(LeadToolCatalog.IsAllowedName("edit_file"));
        Assert.False(LeadToolCatalog.IsAllowedName("run_command"));
        Assert.False(LeadToolCatalog.IsAllowedName("git_push"));
        Assert.False(LeadLegionDecisions.LeadToolAllowed(LeadTool.WriteFile));
        Assert.False(LeadLegionDecisions.LeadToolAllowed(LeadTool.EditFile));
        Assert.False(LeadLegionDecisions.LeadToolAllowed(LeadTool.RunCommand));
        Assert.False(LeadLegionDecisions.LeadToolAllowed(LeadTool.GitPush));
    }

    [Fact]
    public void CA39_PermissionCeiling_And_DestinationPreGrant_BlockEscalationAndUnconfirmedExternal()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero));
        var svc = new LeadCoordinatorService(Wire.Id(), "wi-1", clock);

        // Cannot configure from untrusted surface or without owner confirmation.
        Assert.Throws<DeskError>(() => svc.ConfigurePreGrant(
            new LeadPreGrant(AccessMode.AcceptEdits, ["longe"], 10, 10000, true, clock.Now),
            fromTrustedSurface: false));
        Assert.Throws<DeskError>(() => svc.ConfigurePreGrant(
            new LeadPreGrant(AccessMode.AcceptEdits, ["longe"], 10, 10000, false, clock.Now),
            fromTrustedSurface: true));

        // Dispatch before pre-grant fails.
        var noGrant = svc.Dispatch(Wire.Id(), MakeBrief());
        Assert.False(noGrant.Accepted);
        Assert.Equal("PREGRANT_REQUIRED", noGrant.Code);

        // Owner grants AcceptEdits ceiling and ONLY "longe" + "agent:codex".
        svc.ConfigurePreGrant(
            new LeadPreGrant(AccessMode.AcceptEdits, ["longe", "agent:codex"], 10, 10000, true, clock.Now),
            fromTrustedSurface: true);

        // Negative: Lead tries to pass Full via tool parameter -> deterministically rejected!
        var escalated = svc.Dispatch(Wire.Id(), MakeBrief(mode: AccessMode.Full));
        Assert.False(escalated.Accepted);
        Assert.Equal("PERMISSION_ESCALATION_DENIED", escalated.Code);

        // Negative: Lead tries unconfirmed external CLI destination -> deterministically rejected!
        var unauthDest = svc.Dispatch(Wire.Id(), MakeBrief(dest: "agent:claude", mode: AccessMode.Ask));
        Assert.False(unauthDest.Accepted);
        Assert.Equal("DESTINATION_NOT_PREAUTHORIZED", unauthDest.Code);

        // Negative: Missing visible brief fields -> deterministically rejected!
        var badBrief = svc.Dispatch(Wire.Id(), MakeBrief() with { AcceptanceCriteria = [] });
        Assert.False(badBrief.Accepted);
        Assert.Equal("MISSING_VISIBLE_BRIEF", badBrief.Code);

        // Negative: Non-lead caller rejected.
        var notLead = svc.Dispatch(Wire.Id(), MakeBrief(mode: AccessMode.Ask), callerIsLead: false);
        Assert.False(notLead.Accepted);
        Assert.Equal("NOT_LEAD", notLead.Code);

        // Positive: Narrowing below ceiling succeeds and effective mode == min(ceiling, requested).
        var narrowed = svc.Dispatch(Wire.Id(), MakeBrief(dest: "agent:codex", mode: AccessMode.Ask));
        Assert.True(narrowed.Accepted);
        Assert.Equal(AccessMode.Ask, narrowed.EffectiveMode);
        Assert.StartsWith("longe://session/", narrowed.Child!.PointerUri);

        Assert.False(svc.Dispatch(narrowed.Child.ChildSessionId, MakeBrief(isWrite: false)).Accepted);
        Assert.False(svc.Dispatch(svc.LeadSessionId, MakeBrief(isWrite: false)).Accepted);
        Assert.False(svc.Dispatch(Wire.Id(), MakeBrief(leasePaths: ["src/b"])).Accepted);

        // Budget ceiling violation rejected.
        var overBudget = svc.Dispatch(Wire.Id(), MakeBrief(isWrite: false) with { BudgetCapTokens = 999_999 });
        Assert.False(overBudget.Accepted);
        Assert.Equal("BRIEF_EXCEEDS_BUDGET_CEILING", overBudget.Code);

        // The grant is a total: each brief fits alone, but the third no longer fits what is left.
        Assert.True(svc.Dispatch(Wire.Id(), MakeBrief(isWrite: false)).Accepted);
        Assert.Equal("BRIEF_EXCEEDS_BUDGET_CEILING", svc.Dispatch(Wire.Id(), MakeBrief(isWrite: false)).Code);

        // A fresh owner grant reopens a stopped Lead with a new total.
        svc.CascadeCancel(LeadCascadeTrigger.LeadStop, "USER_STOP");
        Assert.Equal("LEAD_STOPPED", svc.Dispatch(Wire.Id(), MakeBrief(isWrite: false)).Code);
        svc.ConfigurePreGrant(
            new LeadPreGrant(AccessMode.AcceptEdits, ["longe"], 10, 10000, true, clock.Now),
            fromTrustedSurface: true);
        Assert.False(svc.IsStopped);
        Assert.True(svc.Dispatch(Wire.Id(), MakeBrief(isWrite: false)).Accepted);
    }

    [Fact]
    public void CA40_ParallelWriteIsolation_WorktreeOrDisjointLeases_And_NoSiblingFalsePositive()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero));
        var ownership = new WorkItemOwnership(Path.Combine(root, "locks"), "owner-lead", clock);
        var svc = new LeadCoordinatorService(Wire.Id(), "wi-par", clock, ownership);
        svc.ConfigurePreGrant(new LeadPreGrant(AccessMode.AcceptEdits, ["longe"], 20, 50000, true, clock.Now), true);

        var wt1 = Path.Combine(root, "wt-1");
        var wt2 = Path.Combine(root, "wt-2");
        Directory.CreateDirectory(wt1);
        Directory.CreateDirectory(wt2);
        var regSet = new HashSet<string>(StringComparer.Ordinal)
        {
            WorktreeAutoCleanup.Normalize(wt1),
            WorktreeAutoCleanup.Normalize(wt2)
        };

        // First writer in wt1 succeeds.
        var c1 = svc.Dispatch(Wire.Id(), MakeBrief(goal: "模块 A", worktree: wt1), registeredWorktreePaths: regSet);
        Assert.True(c1.Accepted);

        // Second concurrent writer sharing SAME directory (no worktree / no lease) -> rejected!
        var cSame = svc.Dispatch(Wire.Id(), MakeBrief(goal: "模块 B"), registeredWorktreePaths: regSet);
        Assert.False(cSame.Accepted);
        Assert.Equal("PARALLEL_WRITE_UNISOLATED", cSame.Code);

        // Second concurrent writer reusing wt1 -> rejected!
        var cSameWt = svc.Dispatch(Wire.Id(), MakeBrief(goal: "模块 B", worktree: wt1), registeredWorktreePaths: regSet);
        Assert.False(cSameWt.Accepted);
        Assert.Equal("PARALLEL_WRITE_UNISOLATED", cSameWt.Code);

        // Second concurrent writer in distinct registered managed worktree wt2 -> accepted!
        var c2 = svc.Dispatch(Wire.Id(), MakeBrief(goal: "模块 B", worktree: wt2), registeredWorktreePaths: regSet);
        Assert.True(c2.Accepted);

        // Third scenario: same-directory parallel writers with non-overlapping #71 path leases.
        var svcLease = new LeadCoordinatorService(Wire.Id(), "wi-lease", clock, ownership);
        svcLease.ConfigurePreGrant(new LeadPreGrant(AccessMode.AcceptEdits, ["longe"], 20, 50000, true, clock.Now), true);
        var l1 = svcLease.Dispatch(Wire.Id(), MakeBrief(goal: "A", leasePaths: ["src/a"]));
        Assert.True(l1.Accepted);

        // Overlapping path lease (child of src/a) -> rejected!
        var lOverlap = svcLease.Dispatch(Wire.Id(), MakeBrief(goal: "A-sub", leasePaths: ["src/a/sub.cs"]));
        Assert.False(lOverlap.Accepted);
        Assert.Equal("PARALLEL_WRITE_UNISOLATED", lOverlap.Code);

        // Disjoint path lease (src/b) -> accepted and backed by real #71 scope lock!
        var l2 = svcLease.Dispatch(Wire.Id(), MakeBrief(goal: "B", leasePaths: ["src/b"]));
        Assert.True(l2.Accepted);
        var scopeA = LeadPathOverlap.ScopeKey("wi-lease", "src/a");
        var scopeB = LeadPathOverlap.ScopeKey("wi-lease", "src/b");
        Assert.Equal(LeaseState.Held, ownership.InspectLease(scopeA).State);
        Assert.Equal(LeaseState.Held, ownership.InspectLease(scopeB).State);
    }

    [Fact]
    public void CA41_CA43_PointerSummaryClip_EvidenceRejection_And_GroupedSummaryCard()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero));
        var svc = new LeadCoordinatorService(Wire.Id(), "wi-sum", clock);
        svc.ConfigurePreGrant(new LeadPreGrant(AccessMode.Ask, ["longe"], 20, 50000, true, clock.Now), true);

        var idDone = Wire.Id();
        var idNeed = Wire.Id();
        var idRun = Wire.Id();
        var idOral = Wire.Id();
        Assert.True(svc.Dispatch(idDone, MakeBrief("任务 1", isWrite: false)).Accepted);
        Assert.True(svc.Dispatch(idNeed, MakeBrief("任务 2", isWrite: false)).Accepted);
        Assert.True(svc.Dispatch(idRun, MakeBrief("任务 3", isWrite: false)).Accepted);
        Assert.True(svc.Dispatch(idOral, MakeBrief("任务 4", isWrite: false)).Accepted);

        // 1200-char reply clipped safely to <= 600 chars + ellipsis.
        var longReply = new string('测', 1200);
        svc.UpdateStatus(idRun, LeadChildState.Working, longReply);
        Assert.True(svc.GetChild(idRun)!.LastReplySummary.Length <= LeadSummaryClip.MaxChars + 1);

        // Needs user approval.
        svc.UpdateStatus(idNeed, LeadChildState.NeedsYou, "等待批准编辑", needsYouApprovalId: "apr-1");

        // Oral completion without command/observation -> rejected / marked unverified!
        var oral = svc.VerifyCompletionReport(idOral, commandExecuted: null, observation: null, exitCode: null, "我改好了，全部通过！");
        Assert.False(oral.Verified);
        Assert.Equal("MISSING_VERIFICATION_EVIDENCE", oral.Code);
        Assert.True(oral.Child.EvidenceMissing);

        // Completion WITH real command + observation + exit code -> verified done!
        var ok = svc.VerifyCompletionReport(idDone, "dotnet test", "Passed: 12, Failed: 0", 0, "已通过");
        Assert.True(ok.Verified);
        Assert.Equal(LeadChildState.Done, ok.Child.Status);

        var grouped = svc.BuildGroupedSummary();
        Assert.Single(grouped.NeedsYou);
        Assert.Single(grouped.Completed);
        Assert.Single(grouped.InProgress);
        Assert.Single(grouped.Unverified);
        Assert.Empty(grouped.CascadeCancelled);

        // Evidence of a failing command is a failure, not a completion.
        var failed = svc.VerifyCompletionReport(idRun, "dotnet test", "Failed: 1", 1, "已通过");
        Assert.Equal(LeadChildState.Error, failed.Child.Status);
        Assert.Contains(svc.BuildGroupedSummary().NeedsYou, c => c.ChildSessionId == idRun);
    }

    [Fact]
    public async Task CA42_CascadeCancel_ReapsProcessTree_RetractsNeedsYou_AndPreservesDone()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero));
        var wd = new RoundWatchdog("run-casc", new WatchdogPolicy(), clock);
        var svc = new LeadCoordinatorService(Wire.Id(), "wi-casc", clock, watchdog: wd);
        svc.ConfigurePreGrant(new LeadPreGrant(AccessMode.Ask, ["longe"], 20, 50000, true, clock.Now), true);

        var idDone = Wire.Id();
        var idNeed = Wire.Id();
        var idProc = Wire.Id();
        Assert.True(svc.Dispatch(idDone, MakeBrief("已完工", isWrite: false)).Accepted);
        Assert.True(svc.Dispatch(idNeed, MakeBrief("待审批", isWrite: false)).Accepted);
        Assert.True(svc.Dispatch(idProc, MakeBrief("后台子进程", isWrite: false)).Accepted);

        svc.VerifyCompletionReport(idDone, "echo ok", "ok", 0, "done");
        svc.UpdateStatus(idNeed, LeadChildState.NeedsYou, "待批", needsYouApprovalId: "apr-42");

        // Spawn a real isolated child shell with a grandchild sleep so entireProcessTree reap is verified.
        using var proc = Process.Start(new ProcessStartInfo("/bin/sh", "-c \"sleep 60 & wait\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        svc.UpdateStatus(idProc, LeadChildState.Working, "running");
        var hookFired = false;
        svc.AttachExecutionHandle(idProc, proc, () => hookFired = true);

        var receipt = svc.CascadeCancel(LeadCascadeTrigger.LeadStop, "USER_CLICKED_STOP");
        Assert.Equal([idDone], receipt.CompletedWithReceipt);
        Assert.Equal(new[] { idNeed, idProc }.Order(StringComparer.Ordinal).ToArray(), receipt.CascadeCancelled);
        Assert.Equal(["apr-42"], receipt.RetractedApprovalIds);
        Assert.True(hookFired);
        Assert.Contains(proc.Id, receipt.ReapedProcessIds);
        Assert.True(proc.HasExited);
        Assert.Equal(RoundLifecycleState.StoppedByHuman, wd.State);

        // Done stays done; cancelled children stay cascade_cancelled with pending approval retracted.
        Assert.Equal(LeadChildState.Done, svc.GetChild(idDone)!.Status);
        Assert.Equal(LeadChildState.CascadeCancelled, svc.GetChild(idNeed)!.Status);
        Assert.Null(svc.GetChild(idNeed)!.NeedsYouApprovalId);
        Assert.Equal(LeadChildState.CascadeCancelled, svc.GetChild(idProc)!.Status);
        Assert.True(svc.GetChild(idProc)!.ProcessReaped);

        // Cannot dispatch after cascade stop.
        Assert.False(svc.Dispatch(Wire.Id(), MakeBrief("after", isWrite: false)).Accepted);

        // Late in-flight status update cannot resurrect cascade-cancelled child.
        svc.UpdateStatus(idProc, LeadChildState.Working, "zombie");
        Assert.Equal(LeadChildState.CascadeCancelled, svc.GetChild(idProc)!.Status);

        // Also verify AgentDesk Journal persistence & round-trip via single authoritative Journal.
        var store = Path.Combine(root, "desk-store");
        Directory.CreateDirectory(store);
        var binding = new DeskBinding(
            "signed@lead",
            store,
            1,
            "pkg-hash",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
            "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });
        var journal = new Journal(store, binding.Identity, clock);
        await using var desk = new AgentDesk(binding, [new PracticeModel()], clock, journal: journal);
        var sessionId = Wire.Id();
        desk.Invoke("create", JsonSerializer.SerializeToElement(new { session = sessionId }, TestWire.Json), false);
        desk.Invoke("leadConfigure", JsonSerializer.SerializeToElement(new
        {
            session = sessionId,
            maxChildAccessMode = "acceptEdits",
            allowedDestinations = new[] { "longe" },
            maxBudgetRequests = 10,
            maxBudgetTokens = 10000,
            confirmedByOwner = true
        }, TestWire.Json), true);
        // No model is chosen here, so nothing can start. The owner sees an error, not a child that hangs.
        var childId = Wire.Id();
        Assert.Equal("MODEL", Assert.Throws<DeskError>(() => desk.Invoke("leadDispatch", JsonSerializer.SerializeToElement(new
        {
            session = sessionId,
            childSession = childId,
            brief = MakeBrief("dogfood")
        }, TestWire.Json), true)).Code);
        var state = (JsonElement)desk.Invoke("leadState", JsonSerializer.SerializeToElement(new { session = sessionId }, TestWire.Json), false);
        Assert.Equal("Error", Assert.Single(state.GetProperty("children").EnumerateArray()).GetProperty("status").GetString());
        var stopRes = (JsonElement)desk.Invoke("leadStop", JsonSerializer.SerializeToElement(new { session = sessionId, trigger = "watchdog_halt", reason = "STALL" }, TestWire.Json), true);
        Assert.Empty(stopRes.GetProperty("receipt").GetProperty("cascadeCancelled").EnumerateArray());
        var snapshot = stopRes.GetProperty("progress");
        Assert.Equal(sessionId, snapshot.GetProperty("threadId").GetString());
        Assert.Equal("longe.subagent.progress.v1", snapshot.GetProperty("activityType").GetString());
        var child = Assert.Single(snapshot.GetProperty("items").EnumerateArray());
        Assert.Equal(snapshot.GetProperty("runId").GetString(), child.GetProperty("runId").GetString());
        Assert.Equal("Failed", child.GetProperty("status").GetString());
    }

    private sealed class ScriptedLeadModel(Func<Turn, Completion> handler, string id = "lead-scripted") : IModel
    {
        public ModelProfile Profile { get; } = new(
            id, "Lead Scripted", "local", External: false,
            Capacity: 32000, Reserve: 2048, SupportsTools: true, MaxInput: 24000, Dialogue: true);
        public bool AllowRetry => false;
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var reply = handler(turn);
            if (!string.IsNullOrEmpty(reply.Text)) onText(reply.Text);
            return Task.FromResult(reply);
        }
    }

    [Fact]
    public void CA50_ExplicitUpstreamDependencies_AntiSpeculation_And_ReturnPathInvalidation()
    {
        var clock = new ManualClock(new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero));
        var svc = new LeadCoordinatorService(Wire.Id(), "wi-dep", clock);
        svc.ConfigurePreGrant(new LeadPreGrant(AccessMode.AcceptEdits, ["longe"], 20, 50000, true, clock.Now), true);

        var idA = Wire.Id();
        var idB = Wire.Id();
        var idC = Wire.Id();
        var idD = Wire.Id();

        // Missing upstream rejected.
        var missing = svc.Dispatch(idB, MakeBrief("B", isWrite: false) with { DependsOnChildIds = [idA] });
        Assert.False(missing.Accepted);
        Assert.Equal("INVALID_DEPENDENCY", missing.Code);

        // Self-cycle rejected.
        var selfCycle = svc.Dispatch(idA, MakeBrief("A", isWrite: false) with { DependsOnChildIds = [idA] });
        Assert.False(selfCycle.Accepted);
        Assert.Equal("DEPENDENCY_CYCLE", selfCycle.Code);

        // Dispatch upstream A and independent sibling D.
        Assert.True(svc.Dispatch(idA, MakeBrief("A", isWrite: false)).Accepted);
        Assert.True(svc.Dispatch(idD, MakeBrief("D", isWrite: false)).Accepted);
        svc.VerifyCompletionReport(idD, "dotnet test D", "D ok", 0, "D done", artifactDigest: "sha-d-1");

        // Speculative dispatch of B before A finishes with verified evidence is rejected.
        var spec = svc.Dispatch(idB, MakeBrief("B", isWrite: false) with { DependsOnChildIds = [idA] });
        Assert.False(spec.Accepted);
        Assert.Equal("UPSTREAM_NOT_DONE", spec.Code);

        // Once A finishes with verified evidence, B can be dispatched and freezes A's artifact digest.
        var evA = svc.VerifyCompletionReport(idA, "dotnet test A", "A ok", 0, "A done", artifactDigest: "sha-a-1");
        Assert.True(evA.Verified);
        var dispB = svc.Dispatch(idB, MakeBrief("B", isWrite: false) with { DependsOnChildIds = [idA] });
        Assert.True(dispB.Accepted);
        Assert.Equal("sha-a-1", dispB.Child!.ConsumedUpstreamDigests![idA]);

        // Finish B and dispatch transitive downstream C -> finish C.
        svc.VerifyCompletionReport(idB, "dotnet test B", "B ok", 0, "B done", artifactDigest: "sha-b-1");
        var dispC = svc.Dispatch(idC, MakeBrief("C", isWrite: false) with { DependsOnChildIds = [idB] });
        Assert.True(dispC.Accepted);
        svc.VerifyCompletionReport(idC, "dotnet test C", "C ok", 0, "C done", artifactDigest: "sha-c-1");

        // Return-path follow-up on A reworks A and transitively invalidates B & C to StaleUpstream,
        // while independent branch D stays Done!
        var fu = svc.FollowUp(idA, "修正接口返回字段");
        Assert.True(fu.Accepted);
        Assert.Equal(LeadChildState.Working, fu.Child!.Status);
        Assert.Equal(1, fu.Child.Revision);
        Assert.Null(fu.Child.ArtifactDigest);
        Assert.Equal(new[] { idB, idC }.Order(StringComparer.Ordinal).ToArray(), fu.InvalidatedChildIds);
        Assert.Equal(LeadChildState.StaleUpstream, svc.GetChild(idB)!.Status);
        Assert.Equal(LeadChildState.StaleUpstream, svc.GetChild(idC)!.Status);
        Assert.Equal(LeadChildState.Done, svc.GetChild(idD)!.Status);

        var grouped = svc.BuildGroupedSummary();
        Assert.Single(grouped.Completed);
        Assert.Equal(idD, grouped.Completed[0].ChildSessionId);
        Assert.Equal(2, grouped.Unverified.Length);
        Assert.Contains(grouped.Unverified, c => c.ChildSessionId == idB && c.Status == LeadChildState.StaleUpstream);
        Assert.Contains(grouped.Unverified, c => c.ChildSessionId == idC && c.Status == LeadChildState.StaleUpstream);
    }

    [Fact]
    public async Task CA50_LiveLeadFiveTools_DrivesRealChildSession_ApprovalRetraction_AndCascadeStop()
    {
        var clock = new ManualClock(new DateTimeOffset(2027, 1, 2, 12, 30, 0, TimeSpan.Zero));
        var store = Path.Combine(root, "live-lead-store");
        Directory.CreateDirectory(store);

        var leadId = Wire.Id();
        var childA = Wire.Id();
        var childB = Wire.Id();
        string[]? seenLeadTools = null;
        var leadRound = 0;
        var childStartedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var model = new ScriptedLeadModel(turn =>
        {
            if (turn.Session == leadId)
            {
                seenLeadTools = turn.Tools;
                leadRound++;
                if (leadRound == 1)
                {
                    return new Completion("", [
                        new ToolCall("c1", "decompose", JsonSerializer.Serialize(new
                        {
                            goal = "双阶段任务",
                            subtasks = new object[]
                            {
                                new { id = "t1", title = "上游调研" },
                                new { id = "t2", title = "下游汇总", dependsOn = new[] { "t1" } }
                            }
                        }))
                    ], new Usage(10, 10));
                }
                if (leadRound == 2)
                {
                    return new Completion("", [
                        new ToolCall("c2", "dispatch", JsonSerializer.Serialize(new
                        {
                            childSessionId = childA,
                            goal = "执行上游确认任务",
                            acceptanceCriteria = new[] { "用户确认后输出结论" },
                            forbiddenPaths = new[] { "formal/" },
                            budgetCapRequests = 4,
                            budgetCapTokens = 4000,
                            seamInvariants = new[] { "只读不改文件" },
                            destination = "longe",
                            requestedAccessMode = "ask",
                            isWrite = false,
                            prompt = "请向用户发起一次选择题确认"
                        }))
                    ], new Usage(10, 10));
                }
                if (leadRound == 3)
                {
                    // Wait briefly until childA hits its pending ask_user decision, then probe speculative dispatch + read_child_status.
                    childStartedTcs.Task.Wait(TimeSpan.FromSeconds(5));
                    return new Completion("", [
                        new ToolCall("c3", "dispatch", JsonSerializer.Serialize(new
                        {
                            childSessionId = childB,
                            goal = "投机下游",
                            acceptanceCriteria = new[] { "ok" },
                            forbiddenPaths = Array.Empty<string>(),
                            budgetCapRequests = 2,
                            budgetCapTokens = 2000,
                            seamInvariants = new[] { "不变" },
                            destination = "longe",
                            requestedAccessMode = "ask",
                            isWrite = false,
                            dependsOnChildIds = new[] { childA }
                        })),
                        new ToolCall("c4", "read_child_status", JsonSerializer.Serialize(new { childSessionId = childA })),
                        new ToolCall("c5", "summarize", "{}")
                    ], new Usage(10, 10));
                }
                return new Completion("Lead 已派发并发现上游等待确认，已拒绝投机下游。", [], new Usage(10, 10));
            }
            if (turn.Session == childA)
            {
                childStartedTcs.TrySetResult(true);
                return new Completion("需要确认方案", [
                    new ToolCall("ask1", "ask_user", JsonSerializer.Serialize(new
                    {
                        questions = new[]
                        {
                            new
                            {
                                question = "采用哪种方案？",
                                options = new[]
                                {
                                    new { label = "方案甲", detail = "保守实现" },
                                    new { label = "方案乙", detail = "激进实现" }
                                }
                            }
                        }
                    }))
                ], new Usage(10, 10));
            }
            return new Completion("done", [], new Usage(5, 5));
        });

        var binding = new DeskBinding(
            "signed@lead-live",
            store,
            1,
            "pkg-hash",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
            "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });
        var journal = new Journal(store, binding.Identity, clock);
        await using var desk = new AgentDesk(binding, [model], clock, journal: journal);

        desk.Invoke("create", JsonSerializer.SerializeToElement(new { session = leadId }, TestWire.Json), false);
        desk.Invoke("leadConfigure", JsonSerializer.SerializeToElement(new
        {
            session = leadId,
            maxChildAccessMode = "ask",
            allowedDestinations = new[] { "longe" },
            maxBudgetRequests = 12,
            maxBudgetTokens = 20000,
            confirmedByOwner = true
        }, TestWire.Json), true);

        var snap0 = (JsonElement)desk.Invoke("snapshot", JsonSerializer.SerializeToElement(new { session = leadId }, TestWire.Json), false);
        var rev = ((JsonElement)desk.Invoke("route", JsonSerializer.SerializeToElement(new RouteInput(
            leadId, snap0.GetProperty("seq").GetInt64(), model.Profile.Id, [], External: false), TestWire.Json), true))
            .GetProperty("revision").GetString()!;

        desk.Invoke("draft", JsonSerializer.SerializeToElement(new { session = leadId, version = 0L, text = "协调执行双阶段任务" }, TestWire.Json), false);
        var before = (JsonElement)desk.Invoke("snapshot", JsonSerializer.SerializeToElement(new { session = leadId }, TestWire.Json), false);
        desk.Invoke("submit", JsonSerializer.SerializeToElement(new Submission(
            leadId, Wire.Id(), before.GetProperty("seq").GetInt64(), before.GetProperty("draftVersion").GetInt64(),
            rev, model.Profile.Id, "协调执行双阶段任务"), TestWire.Json), false);

        // Wait until Lead turn finishes and childA reaches Waiting (needs_you).
        JsonElement leadSnap;
        JsonElement childSnap = default;
        var hasChildSnap = false;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        do
        {
            await Task.Delay(25);
            leadSnap = (JsonElement)desk.Invoke("snapshot", JsonSerializer.SerializeToElement(new { session = leadId }, TestWire.Json), false);
            try
            {
                childSnap = (JsonElement)desk.Invoke("snapshot", JsonSerializer.SerializeToElement(new { session = childA }, TestWire.Json), false);
                hasChildSnap = true;
            }
            catch (DeskError de) when (de.Code == "NO_SESSION")
            {
                hasChildSnap = false;
            }
        } while ((leadSnap.GetProperty("busy").GetBoolean() || !hasChildSnap || childSnap.GetProperty("phase").GetString() != "waiting") &&
                 DateTimeOffset.UtcNow < deadline);
        Assert.True(hasChildSnap);

        // 1. Lead model physically received ONLY the 5 stripped coordination tools.
        Assert.NotNull(seenLeadTools);
        Assert.Equal(LeadToolCatalog.AllowedNames.Order(StringComparer.Ordinal).ToArray(),
            seenLeadTools!.Order(StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain("write_file", seenLeadTools!);
        Assert.DoesNotContain("edit_file", seenLeadTools!);
        Assert.DoesNotContain("run_command", seenLeadTools!);

        // 2. Child A is really paused in Waiting with an active pending ask_user Decision,
        // and Lead state reflects NeedsYou with the exact Decision ID; speculative child B was NOT dispatched.
        Assert.Equal("waiting", childSnap.GetProperty("phase").GetString());
        var liveDecisionId = childSnap.GetProperty("ask").GetProperty("decision").GetString()!;
        Assert.False(string.IsNullOrEmpty(liveDecisionId));

        var leadState = (JsonElement)desk.Invoke("leadState", JsonSerializer.SerializeToElement(new { session = leadId }, TestWire.Json), false);
        var childRows = leadState.GetProperty("children").EnumerateArray().ToArray();
        Assert.Single(childRows);
        Assert.Equal(childA, childRows[0].GetProperty("childSessionId").GetString());
        Assert.Equal("NeedsYou", childRows[0].GetProperty("status").GetString());
        Assert.Equal(liveDecisionId, childRows[0].GetProperty("needsYouApprovalId").GetString());

        // 3. LeadStop atomically stops the real child Job and retracts its live pending decision!
        var stopRes = (JsonElement)desk.Invoke("leadStop", JsonSerializer.SerializeToElement(new
        {
            session = leadId,
            trigger = "lead_stop",
            reason = "USER_STOP"
        }, TestWire.Json), true);
        var receipt = stopRes.GetProperty("receipt");
        Assert.Contains(childA, receipt.GetProperty("cascadeCancelled").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains(liveDecisionId, receipt.GetProperty("retractedApprovalIds").EnumerateArray().Select(e => e.GetString()));

        // Wait until childA transitions out of busy/waiting cleanly.
        var stopDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
        do
        {
            await Task.Delay(25);
            childSnap = (JsonElement)desk.Invoke("snapshot", JsonSerializer.SerializeToElement(new { session = childA }, TestWire.Json), false);
        } while (childSnap.GetProperty("busy").GetBoolean() && DateTimeOffset.UtcNow < stopDeadline);

        Assert.False(childSnap.GetProperty("busy").GetBoolean());
        Assert.False(childSnap.TryGetProperty("ask", out var askAfter) && askAfter.ValueKind != JsonValueKind.Null);
    }

    private static LeadCoordinatorService Service(ManualClock clock, string id = "wi")
    {
        var svc = new LeadCoordinatorService(Wire.Id(), id, clock);
        svc.ConfigurePreGrant(new LeadPreGrant(AccessMode.AcceptEdits, ["longe"], 20, 20000, true, clock.Now), true);
        return svc;
    }

    [Fact]
    public void CA50_FollowUp_RechecksBusyUpstreamAndWriters_AndRunningWorkIsComparedWhenItEnds()
    {
        var svc = Service(new ManualClock(DateTimeOffset.UtcNow));
        string a = Wire.Id(), b = Wire.Id(), w1 = Wire.Id(), w2 = Wire.Id();
        Assert.Equal(AccessMode.Plan, svc.Dispatch(a, MakeBrief("A", mode: AccessMode.AcceptEdits, isWrite: false)).EffectiveMode);
        Assert.Equal("CHILD_BUSY", svc.FollowUp(a, "再来").Code);
        Assert.Equal(0, svc.GetChild(a)!.Revision);
        svc.VerifyCompletionReport(a, "t", "ok", 0);

        // B runs on A's first output. A is reworked meanwhile, so B's result is already out of date.
        Assert.True(svc.Dispatch(b, MakeBrief("B", isWrite: false) with { DependsOnChildIds = [a] }).Accepted);
        Assert.True(svc.FollowUp(a, "改字段", invalidateOutput: false).Accepted);
        svc.VerifyCompletionReport(a, "t", "ok 2", 0);
        Assert.Equal("UPSTREAM_CHANGED", svc.VerifyCompletionReport(b, "t", "ok", 0).Code);
        Assert.Equal(LeadChildState.StaleUpstream, svc.GetChild(b)!.Status);

        // A stale child starts again only on a finished upstream, and takes its new output.
        Assert.True(svc.FollowUp(a, "再改").Accepted);
        Assert.Equal("UPSTREAM_NOT_DONE", svc.FollowUp(b, "重验").Code);
        svc.VerifyCompletionReport(a, "t", "ok 3", 0);
        Assert.Equal(svc.GetChild(a)!.ArtifactDigest, svc.FollowUp(b, "重验").Child!.ConsumedUpstreamDigests![a]);
        Assert.True(svc.VerifyCompletionReport(b, "t", "ok", 0).Verified);

        // Changed output reaches finished work even when the Lead said nothing would change.
        Assert.True(svc.FollowUp(a, "只问一句", invalidateOutput: false).Accepted);
        Assert.Equal(LeadChildState.Done, svc.GetChild(b)!.Status);
        svc.VerifyCompletionReport(a, "t", "ok 4", 0);
        Assert.Equal(LeadChildState.StaleUpstream, svc.GetChild(b)!.Status);

        var two = Service(new ManualClock(DateTimeOffset.UtcNow), "wi-2");
        Assert.True(two.Dispatch(w1, MakeBrief("W1")).Accepted);
        two.VerifyCompletionReport(w1, "t", "ok", 0);
        Assert.True(two.Dispatch(w2, MakeBrief("W2")).Accepted);
        Assert.Equal("PARALLEL_WRITE_UNISOLATED", two.FollowUp(w1, "再改").Code);
    }

    [Fact]
    public void CA41_FailedLaunchIsAnErrorAndGivesItsBudgetBack_AndOldOrHiddenFailuresAreNotProof()
    {
        var svc = Service(new ManualClock(DateTimeOffset.UtcNow));
        for (var i = 0; i < 6; i++)
        {
            var id = Wire.Id();
            Assert.True(svc.Dispatch(id, MakeBrief()).Accepted);
            Assert.Equal(LeadChildState.Error, svc.FailLaunch(id, "MODEL").Status);
        }

        TurnCheckCommand Ran(string command, int exit, long seq, bool after) =>
            new(command, exit, false, false, exit != 0, "1s", after, seq, seq.ToString());
        TurnCheckSummary Check(params TurnCheckCommand[] commands) =>
            new("t", 1, 1, 9, JobState.Completed, "", "", "", "", 0, 0, 0, null, null, false, [], commands, [], [], 0, []);
        Assert.Null(AgentDesk.LeadEvidence(Check(Ran("npm test", 0, 2, after: false))));
        Assert.Equal("npm test", AgentDesk.LeadEvidence(Check(Ran("npm test", 1, 2, true), Ran("ls", 0, 3, true)))!.Command);
        Assert.Equal(0, AgentDesk.LeadEvidence(Check(Ran("npm test", 1, 2, true), Ran("npm test", 0, 3, true)))!.ExitCode);
    }

    private sealed class LiveLead : IAsyncDisposable
    {
        internal readonly string Id = Wire.Id(), Repo, Tree, Store;
        private readonly DeskBinding binding;
        internal readonly List<IModel> Extra = [];
        private readonly IModel model;
        private AgentDesk desk;

        internal LiveLead(string root, Func<Turn, Completion> handler)
        {
            Repo = Path.Combine(root, "repo");
            Tree = Path.Combine(root, "tree");
            Store = Path.Combine(root, "live-store");
            Directory.CreateDirectory(Repo);
            Directory.CreateDirectory(Store);
            Git(Repo, "init", "-b", "main");
            Git(Repo, "config", "user.email", "t@example.com");
            Git(Repo, "config", "user.name", "t");
            File.WriteAllText(Path.Combine(Repo, "app.txt"), "hello\n");
            Git(Repo, "add", ".");
            Git(Repo, "commit", "-m", "initial");
            Git(Repo, "worktree", "add", "-b", "lane", Tree, "HEAD");
            var parent = WorktreeAutoCleanup.Normalize(Repo);
            var tree = WorktreeAutoCleanup.Normalize(Tree);
            var target = WorktreeAutoCleanup.ComputeWorkspaceId(tree);
            new ManagedWorktreeStore(Store).Upsert(new ManagedWorktreeEntry(target, tree,
                WorktreeAutoCleanup.ComputeWorkspaceId(parent), parent, "lane", DateTimeOffset.UtcNow,
                EffectiveWorkspaceId: target, EffectiveRootPath: tree));
            binding = new DeskBinding("signed@live", Store, 1, "pkg-hash",
                ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"], "doc-v1",
                (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });
            model = new ScriptedLeadModel(handler);
            desk = Open();
            Call("create", new { session = Id });
            Call("project", new { session = Id, expected = Seq(Id), root = Repo }, true);
            Call("leadConfigure", new
            {
                session = Id, maxChildAccessMode = "acceptEdits", allowedDestinations = new[] { "longe" },
                maxBudgetRequests = 40, maxBudgetTokens = 90000, confirmedByOwner = true
            }, true);
            Call("route", new RouteInput(Id, Seq(Id), model.Profile.Id, [], External: false), true);
        }

        private AgentDesk Open() => new(binding, [model, .. Extra], TimeProvider.System, journal: new Journal(Store, binding.Identity, TimeProvider.System));
        internal async Task Reopen() { await desk.DisposeAsync(); desk = Open(); }
        internal JsonElement Call(string op, object value, bool owner = false) =>
            (JsonElement)desk.Invoke(op, JsonSerializer.SerializeToElement(value, TestWire.Json), owner);
        internal long Seq(string id) => Call("snapshot", new { session = id }).GetProperty("seq").GetInt64();
        internal JsonElement Child(string id) => Call("leadState", new { session = Id }).GetProperty("children")
            .EnumerateArray().Single(c => c.GetProperty("childSessionId").GetString() == id);
        internal string Dispatch(LeadBrief brief)
        {
            var id = Wire.Id();
            Call("leadDispatch", new { session = Id, childSession = id, brief }, true);
            return id;
        }
        internal string Submit(string text)
        {
            var snap = Call("snapshot", new { session = Id });
            Call("draft", new { session = Id, version = snap.GetProperty("draftVersion").GetInt64(), text });
            snap = Call("snapshot", new { session = Id });
            Call("submit", new Submission(Id, Wire.Id(), snap.GetProperty("seq").GetInt64(), snap.GetProperty("draftVersion").GetInt64(),
                snap.GetProperty("revision").GetString()!, model.Profile.Id, text));
            return Call("snapshot", new { session = Id }).GetProperty("task").GetString()!;
        }
        internal async Task<JsonElement> Until(Func<JsonElement> read, Func<JsonElement, bool> done)
        {
            for (var i = 0; i < 400; i++)
            {
                var now = read();
                if (done(now)) return now;
                await Task.Delay(25);
            }
            throw new TimeoutException(read().ToString());
        }
        internal Task<JsonElement> Settled(string id) => Until(() => Child(id),
            c => c.GetProperty("status").GetString() is not ("Starting" or "Working" or "NeedsYou"));
        internal Task Idle() => Until(() => Call("snapshot", new { session = Id }), s => !s.GetProperty("busy").GetBoolean());
        public ValueTask DisposeAsync() => desk.DisposeAsync();

        private static void Git(string cwd, params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var p = Process.Start(start)!;
            var error = p.StandardError.ReadToEndAsync();
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, error.Result);
        }
    }

    private static Completion Say(string text, params ToolCall[] calls) => new(text, calls, new Usage(10, 10));

    [Fact]
    public async Task CA40_WriteChildWorksInItsOwnTree_UnprovenWorkIsNotDone_AndExistingSessionsAreLeftAlone()
    {
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var live = new LiveLead(root, turn =>
        {
            seen.Enqueue(string.Join("\n", turn.Messages.Select(m => m.Content)));
            return turn.Messages.Any(m => m.Role == "tool") ? Say("改好了，测试全过。")
                : Say("", new ToolCall("w", "write_file", JsonSerializer.Serialize(new { path = "new.txt", content = "x\n" })));
        });
        var brief = MakeBrief(mode: AccessMode.AcceptEdits, worktree: live.Tree) with { Instruction = "先写 new.txt" };
        var child = live.Dispatch(brief);
        var end = await live.Settled(child);
        Assert.Equal("Idle", end.GetProperty("status").GetString());
        Assert.Equal("MISSING_VERIFICATION_EVIDENCE", end.GetProperty("terminalReason").GetString());
        Assert.True(File.Exists(Path.Combine(live.Tree, "new.txt")));
        Assert.False(File.Exists(Path.Combine(live.Repo, "new.txt")));
        Assert.Contains(seen, text => text.Contains("formal/") && text.Contains("单元测试全部通过") && text.Contains("先写 new.txt"));

        var mine = Wire.Id();
        live.Call("create", new { session = mine });
        var before = live.Seq(mine);
        Assert.Equal("INVALID_CHILD_SESSION", Assert.Throws<DeskError>(() =>
            live.Call("leadDispatch", new { session = live.Id, childSession = mine, brief }, true)).Code);
        Assert.Equal(before, live.Seq(mine));
        Assert.Equal("WORKTREE_NOT_FOUND", Assert.Throws<DeskError>(() =>
            live.Dispatch(brief with { WorktreePath = Path.Combine(root, "elsewhere") })).Code);
    }

    [Fact]
    public async Task CA39_ChildStopsAtItsOwnBudget()
    {
        await using var live = new LiveLead(root, turn => Say("", new ToolCall("r" + turn.Messages.Length, "read_file",
            JsonSerializer.Serialize(new { path = "app.txt", start = turn.Messages.Length }))));
        var child = live.Dispatch(MakeBrief(isWrite: false) with { BudgetCapRequests = 2 });
        var end = await live.Settled(child);
        Assert.Equal("Error", end.GetProperty("status").GetString());
        Assert.Equal("BUDGET", end.GetProperty("terminalReason").GetString());
        Assert.Equal(2, live.Call("snapshot", new { session = child }).GetProperty("history").EnumerateArray()
            .Count(e => e.GetProperty("item").GetProperty("kind").GetString() == "dispatch"));
    }

    [Fact]
    public async Task CA50_FollowUpRunsANewTurn_StalesDownstream_AndReopeningRestoresTheSameState()
    {
        string? target = null, leadId = null;
        var asked = 0;
        await using var live = new LiveLead(root, turn =>
        {
            if (turn.Session != leadId) return Say("结论 " + Interlocked.Increment(ref asked));
            return turn.Messages.Any(m => m.Role == "tool") ? Say("已追问。")
                : Say("", new ToolCall("f", "follow_up", JsonSerializer.Serialize(new { childSessionId = target, instruction = "换个角度" })));
        });
        leadId = live.Id;
        var a = live.Dispatch(MakeBrief("A", isWrite: false));
        target = a;
        Assert.Equal("Done", (await live.Settled(a)).GetProperty("status").GetString());
        await live.Reopen();
        Assert.Equal("Done", live.Child(a).GetProperty("status").GetString());
        var b = live.Dispatch(MakeBrief("B", isWrite: false) with { DependsOnChildIds = [a] });
        Assert.Equal("Done", (await live.Settled(b)).GetProperty("status").GetString());

        live.Submit("追问 A");
        await live.Idle();
        var end = await live.Settled(a);
        Assert.Equal("Done", end.GetProperty("status").GetString());
        Assert.Equal("结论 3", end.GetProperty("lastReplySummary").GetString());
        Assert.Equal("StaleUpstream", live.Child(b).GetProperty("status").GetString());

        var before = live.Call("leadState", new { session = live.Id }).GetProperty("children").ToString();
        await live.Reopen();
        var after = live.Call("leadState", new { session = live.Id }).GetProperty("children");
        Assert.Equal(["Done", "StaleUpstream"], after.EnumerateArray().Select(c => c.GetProperty("status").GetString()!).Order());
        Assert.Equal(live.Child(a).GetProperty("artifactDigest").GetString(), end.GetProperty("artifactDigest").GetString());
        Assert.NotEmpty(before);
    }

    [Fact]
    public async Task CA42_StoppingTheLeadsOwnTurnStopsItsChildren()
    {
        string? leadId = null;
        var ask = JsonSerializer.Serialize(new { questions = new[] { new { question = "选哪种？", options = new[] {
            new { label = "甲", detail = "a" }, new { label = "乙", detail = "b" } } } } });
        await using var live = new LiveLead(root, turn => turn.Session == leadId
            ? Say("", new ToolCall("s" + turn.Messages.Length, "read_child_status", "{}"))
            : Say("请选择", new ToolCall("q", "ask_user", ask)));
        leadId = live.Id;
        var child = live.Dispatch(MakeBrief(isWrite: false));
        await live.Until(() => live.Child(child), c => c.GetProperty("status").GetString() == "NeedsYou");
        // The turn may already have ended by its own step limit. Only a stop that was accepted must cascade.
        var task = live.Submit("看进度");
        live.Call("stop", new { session = live.Id, task });
        Assert.Equal("CascadeCancelled", live.Child(child).GetProperty("status").GetString());
        await live.Until(() => live.Call("snapshot", new { session = child }), s => !s.GetProperty("busy").GetBoolean());
        await live.Idle();
        await live.Reopen();
        Assert.Equal("CascadeCancelled", live.Child(child).GetProperty("status").GetString());
    }

    [Fact]
    public async Task CA38_LeadSessionRejectsLocalAgentAndNonLongeExecutor()
    {
        var kind = LocalAgents.All[0];
        var local = new LocalAgent(kind, () => [kind.Package], _ => "/bin/sh");
        var model = new ScriptedLeadModel(_ => Say("ok"));
        var store = Path.Combine(root, "lead-local-guard");
        Directory.CreateDirectory(store);
        var binding = new DeskBinding("signed@lead-guard", store, 1, "pkg-hash",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"], "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });
        await using var desk = new AgentDesk(binding, [model, local], TimeProvider.System,
            journal: new Journal(store, binding.Identity, TimeProvider.System));
        JsonElement Call(string op, object value, bool owner = false) =>
            (JsonElement)desk.Invoke(op, JsonSerializer.SerializeToElement(value, TestWire.Json), owner);

        var id = Wire.Id();
        Call("create", new { session = id });
        Call("leadConfigure", new
        {
            session = id, maxChildAccessMode = "acceptEdits", allowedDestinations = new[] { "longe" },
            maxBudgetRequests = 10, maxBudgetTokens = 50000, confirmedByOwner = true
        }, true);

        // Switching a Lead session to a LocalAgent must never bypass CR-30 tool stripping.
        var snap = Call("snapshot", new { session = id });
        Call("route", new RouteInput(id, snap.GetProperty("seq").GetInt64(), local.Profile.Id, [], External: true), true);
        snap = Call("snapshot", new { session = id });
        Call("draft", new { session = id, version = snap.GetProperty("draftVersion").GetInt64(), text = "请改文件" });
        snap = Call("snapshot", new { session = id });
        var localErr = Assert.Throws<DeskError>(() => Call("submit", new Submission(
            id, Wire.Id(), snap.GetProperty("seq").GetInt64(), snap.GetProperty("draftVersion").GetInt64(),
            snap.GetProperty("revision").GetString()!, local.Profile.Id, "请改文件")));
        Assert.Equal("LEAD_EXECUTOR_UNSUPPORTED", localErr.Code);

        // Switching back to the Longe dialogue model with non-longe executor ("liupei") is also rejected.
        Call("route", new RouteInput(id, snap.GetProperty("seq").GetInt64(), model.Profile.Id, [], External: false), true);
        snap = Call("snapshot", new { session = id });
        var execErr = Assert.Throws<DeskError>(() => Call("submit", new Submission(
            id, Wire.Id(), snap.GetProperty("seq").GetInt64(), snap.GetProperty("draftVersion").GetInt64(),
            snap.GetProperty("revision").GetString()!, model.Profile.Id, "请改文件", Executor: "liupei")));
        Assert.Equal("LEAD_EXECUTOR_UNSUPPORTED", execErr.Code);
    }

    [Fact]
    public async Task CA40_LiveDeskWiresWorkItemOwnershipForDisjointLeaseParallelWrites()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var live = new LiveLead(root, turn =>
        {
            gate.Task.GetAwaiter().GetResult();
            return Say("done");
        });
        try
        {
            // Two concurrent write children in the same project directory with disjoint #71 path leases must succeed.
            var c1 = live.Dispatch(MakeBrief("改 A", isWrite: true) with { LeasePaths = ["src/a.cs"] });
            var c2 = live.Dispatch(MakeBrief("改 B", isWrite: true) with { LeasePaths = ["src/b.cs"] });
            Assert.NotEqual(c1, c2);

            // An overlapping lease while c1 is in flight must be rejected.
            var overlap = Assert.Throws<DeskError>(() =>
                live.Dispatch(MakeBrief("重叠", isWrite: true) with { LeasePaths = ["src/a.cs"] }));
            Assert.Equal("PARALLEL_WRITE_UNISOLATED", overlap.Code);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task CA41_FollowUpAfterPreCreateLaunchFailureCreatesChildAndReclaimsBudget()
    {
        // Unit-level: budget refunded on Revision==0 FailLaunch must be reclaimed on FollowUp (never bypassed).
        var svc = Service(new ManualClock(DateTimeOffset.UtcNow));
        svc.ConfigurePreGrant(new LeadPreGrant(AccessMode.AcceptEdits, ["longe"], 5, 50_000, true, DateTimeOffset.UtcNow), true);
        var first = Wire.Id();
        var second = Wire.Id();
        Assert.True(svc.Dispatch(first, MakeBrief("第一路") with { BudgetCapRequests = 4, BudgetCapTokens = 40_000 }).Accepted);
        Assert.Equal(LeadChildState.Error, svc.FailLaunch(first, "MODEL").Status);
        // Refunded budget lets second child take 4 requests; now only 1 request remains.
        Assert.True(svc.Dispatch(second, MakeBrief("第二路") with { BudgetCapRequests = 4, BudgetCapTokens = 40_000 }).Accepted);
        var denied = svc.FollowUp(first, "重试第一路");
        Assert.False(denied.Accepted);
        Assert.Equal("BRIEF_EXCEEDS_BUDGET_CEILING", denied.Code);

        // Live AgentDesk: the first launch fails before the child session exists. After a restart the model is
        // there, and FollowUp must create the child instead of failing with NO_SESSION.
        string? leadId = null;
        string? childId = null;
        await using var live = new LiveLead(root, turn => turn.Session != leadId ? Say("重试成功") :
            turn.Messages.Any(m => m.Role == "tool") ? Say("已重派。") :
            Say("", new ToolCall("fu", "follow_up", JsonSerializer.Serialize(new { childSessionId = childId, instruction = "再试一次" }))));
        leadId = live.Id;
        live.Call("leadConfigure", new
        {
            session = live.Id, maxChildAccessMode = "acceptEdits", allowedDestinations = new[] { "longe", "late-model" },
            maxBudgetRequests = 20, maxBudgetTokens = 50000, confirmedByOwner = true
        }, true);
        childId = Wire.Id();
        var launchErr = Assert.Throws<DeskError>(() => live.Call("leadDispatch", new
        {
            session = live.Id, childSession = childId,
            brief = MakeBrief("首次模型未就绪", isWrite: false) with { Destination = "late-model" }
        }, true));
        Assert.Equal("MODEL", launchErr.Code);
        Assert.Equal("Error", live.Child(childId).GetProperty("status").GetString());
        Assert.Throws<DeskError>(() => live.Call("snapshot", new { session = childId }));

        live.Extra.Add(new ScriptedLeadModel(_ => Say("重试成功"), "late-model"));
        await live.Reopen();
        Assert.True(live.Child(childId).GetProperty("budgetReleased").GetBoolean());
        live.Submit("追问重试");
        await live.Idle();
        var done = await live.Settled(childId);
        Assert.Equal("Done", done.GetProperty("status").GetString());
        Assert.False(done.GetProperty("budgetReleased").GetBoolean());
    }

    [Theory]
    [InlineData(nameof(LeadChildState.Error))]
    [InlineData(nameof(LeadChildState.Stopped))]
    [InlineData(nameof(LeadChildState.Idle))]
    public void CA40_EndedChildGivesItsPathLeaseBack(string state)
    {
        var ended = Enum.Parse<LeadChildState>(state);
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var ownership = new WorkItemOwnership(Path.Combine(root, "leases"), "signed@lease", clock);
        LeadCoordinatorService Open()
        {
            var opened = new LeadCoordinatorService("lead-1", "lead-wi", clock, ownership);
            opened.ConfigurePreGrant(new LeadPreGrant(AccessMode.AcceptEdits, ["longe"], 40, 90_000, true, clock.Now), true);
            return opened;
        }
        void End(LeadCoordinatorService on, string id)
        {
            if (ended == LeadChildState.Idle) Assert.False(on.VerifyCompletionReport(id, null, null, null, "改好了").Verified);
            else on.UpdateStatus(id, ended);
        }
        var svc = Open();
        var brief = MakeBrief("改 A", isWrite: true) with { LeasePaths = ["src/a.cs"] };
        var first = Wire.Id();
        Assert.True(svc.Dispatch(first, brief).Accepted);
        End(svc, first);

        // Rework of the same child takes the path again, and the next child can have it afterwards.
        var rework = svc.FollowUp(first, "补上验证");
        Assert.True(rework.Accepted, rework.Code);
        End(svc, first);
        var second = Wire.Id();
        var next = svc.Dispatch(second, brief);
        Assert.True(next.Accepted, next.Code);

        // After a restart the lease exists only on disk.
        var reopened = Open();
        reopened.Restore(next.Child!);
        End(reopened, second);
        var third = reopened.Dispatch(Wire.Id(), brief);
        Assert.True(third.Accepted, third.Code);
    }

    [Fact]
    public async Task M17_LeadStop_ProjectsRealCascadeCancelledSubagentProgress()
    {
        string? leadId = null;
        var ask = JsonSerializer.Serialize(new { questions = new[] { new { question = "选哪种？", options = new[] {
            new { label = "甲", detail = "a" }, new { label = "乙", detail = "b" } } } } });
        await using var live = new LiveLead(root, turn => turn.Session == leadId
            ? Say("等待子线程。")
            : Say("请选择", new ToolCall("q", "ask_user", ask)));
        leadId = live.Id;
        var child = live.Dispatch(MakeBrief(isWrite: false));
        await live.Until(() => live.Child(child), c => c.GetProperty("status").GetString() == "NeedsYou");
        var stopRes = live.Call("leadStop", new { session = live.Id, trigger = "watchdog_halt", reason = "STALL" }, owner: true);
        var cancelledId = Assert.Single(stopRes.GetProperty("receipt").GetProperty("cascadeCancelled").EnumerateArray()).GetString();
        Assert.Equal(child, cancelledId);
        var snapshot = stopRes.GetProperty("progress");
        Assert.Equal(live.Id, snapshot.GetProperty("threadId").GetString());
        Assert.Equal("longe.subagent.progress.v1", snapshot.GetProperty("activityType").GetString());
        var item = Assert.Single(snapshot.GetProperty("items").EnumerateArray());
        Assert.Equal(snapshot.GetProperty("runId").GetString(), item.GetProperty("runId").GetString());
        Assert.Equal("CascadeCancelled", item.GetProperty("status").GetString());
        Assert.Equal(child, item.GetProperty("subagentRunId").GetString());
        await live.Until(() => live.Call("snapshot", new { session = child }), s => !s.GetProperty("busy").GetBoolean());
    }
}
