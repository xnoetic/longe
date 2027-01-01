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
        var childId = Wire.Id();
        desk.Invoke("leadDispatch", JsonSerializer.SerializeToElement(new
        {
            session = sessionId,
            childSession = childId,
            brief = MakeBrief("dogfood")
        }, TestWire.Json), true);
        var state = (JsonElement)desk.Invoke("leadState", JsonSerializer.SerializeToElement(new { session = sessionId }, TestWire.Json), false);
        Assert.Single(state.GetProperty("children").EnumerateArray());
        var stopRes = (JsonElement)desk.Invoke("leadStop", JsonSerializer.SerializeToElement(new { session = sessionId, trigger = "watchdog_halt", reason = "STALL" }, TestWire.Json), true);
        Assert.Single(stopRes.GetProperty("receipt").GetProperty("cascadeCancelled").EnumerateArray());
        var snapshot = stopRes.GetProperty("progress");
        Assert.Equal(sessionId, snapshot.GetProperty("threadId").GetString());
        Assert.Equal("longe.subagent.progress.v1", snapshot.GetProperty("activityType").GetString());
        var child = Assert.Single(snapshot.GetProperty("items").EnumerateArray());
        Assert.Equal(snapshot.GetProperty("runId").GetString(), child.GetProperty("runId").GetString());
        Assert.Equal("CascadeCancelled", child.GetProperty("status").GetString());
        Assert.Equal(stopRes.GetProperty("receipt").GetProperty("cascadeCancelled")[0].GetString(),
            child.GetProperty("subagentRunId").GetString());
    }
}
