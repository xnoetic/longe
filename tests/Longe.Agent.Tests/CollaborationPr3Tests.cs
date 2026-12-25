using Longe.Agent;
using Longe.LocalStorage;
using Xunit;

namespace Longe.Agent.Tests;

// Collaboration PR 3 (#72, #68 M9-A, #70 deliverable/shadow): CA-21..CA-29 offline tests (D-20).
public sealed class CollaborationPr3Tests : IDisposable
{
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string root;

    public CollaborationPr3Tests()
    {
        root = Path.Combine(Path.GetTempPath(), "longe-collab-pr3-" + Wire.Id());
        OwnerOnlyPath.EnsureDirectory(root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }

    private static RuntimeCapabilitySnapshot MakeSnapshot() =>
        new(
            Wire.Hash(Wire.Utf8.GetBytes("snap-1")),
            "longe-agent", "1.0.0", 1, "local", "practice", "离线练习", "local", false,
            "local-practice", "1.0", "practice-1.0",
            Wire.Hash(Wire.Utf8.GetBytes("contract")),
            Wire.Hash(Wire.Utf8.GetBytes("tools")),
            8192, 1024, 7168,
            new DateTimeOffset(2026, 12, 25, 16, 0, 0, TimeSpan.Zero),
            new ModelCapabilities(
                new(CapabilityAvailability.Available, VerificationStatus.Verified),
                new(CapabilityAvailability.Available, VerificationStatus.Verified),
                new(CapabilityAvailability.Limited, VerificationStatus.Verified),
                new(CapabilityAvailability.Available, VerificationStatus.Verified),
                new(CapabilityAvailability.Available, VerificationStatus.Verified),
                new(CapabilityAvailability.Available, VerificationStatus.Verified),
                new(CapabilityAvailability.Available, VerificationStatus.Verified),
                new(CapabilityAvailability.Available, VerificationStatus.Verified),
                new(CapabilityAvailability.Available, VerificationStatus.Verified),
                new(CapabilityAvailability.Unavailable, VerificationStatus.Verified),
                new(CapabilityAvailability.Available, VerificationStatus.Verified)));

    [Fact]
    public void CA21_CA22_CA23_Watchdog_ObjectiveProgress_HealthyLongTask_And_ExitFailClosed()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 25, 16, 0, 0, TimeSpan.Zero));
        var wd = new RoundWatchdog("run-wd", new WatchdogPolicy(MaxStepsWithoutProgress: 3, MaxBudgetShareWithoutProgress: 0.5m), clock);

        // Self-ticked todo and heartbeat do NOT count as progress.
        Assert.False(wd.Observe(ProgressEventKind.HeartbeatOnly, 0, 1000).CountsAsProgress);
        Assert.False(wd.Observe(ProgressEventKind.SelfTickedTodo, 100, 1000).CountsAsProgress);
        Assert.False(wd.Observe(ProgressEventKind.SelfTickedTodo, 200, 1000).CountsAsProgress);
        var stall = wd.Observe(ProgressEventKind.SelfTickedTodo, 300, 1000, "cp-1");
        Assert.True(stall.ShouldPauseNextPaidStep);
        Assert.Equal("NO_PROGRESS_STEPS", stall.PauseReason);
        Assert.NotNull(stall.NewAlert);

        // Duplicate alert is deduplicated (no spam).
        var dup = wd.Observe(ProgressEventKind.SelfTickedTodo, 350, 1000, "cp-1");
        Assert.Null(dup.NewAlert);

        // Healthy long task with real evidence and explicit waiting never falsely pauses.
        var healthy = new RoundWatchdog("run-healthy", new WatchdogPolicy(MaxStepsWithoutProgress: 3, MaxBudgetShareWithoutProgress: 0.5m), clock);
        for (var i = 1; i <= 10; i++)
        {
            Assert.False(healthy.Observe(ProgressEventKind.SelfTickedTodo, i * 100, 10000).ShouldPauseNextPaidStep);
            Assert.True(healthy.Observe(ProgressEventKind.NewEvidence, i * 100 + 50, 10000).CountsAsProgress);
            Assert.False(healthy.Observe(ProgressEventKind.PendingApproval, i * 100 + 50, 10000).ShouldPauseNextPaidStep);
        }

        // Watchdog exits -> budget gate stays fail-closed!
        var goLedger = new GoLedger(root, "owner-wd", clock);
        var budget = new CrossRoleBudgetLedger(goLedger);
        budget.ConfigureRun(new CrossRoleBudgetCap("run-wd", MaxRequests: 5, MaxTokens: 5000, FailClosedWhenWatchdogDown: true));
        healthy.MarkExited();
        var denied = budget.Reserve(new("run-wd", "executor", "deepseek", "ds-1", "c1", "att-down", 100, 100,
            WatchdogOk: healthy.EffectiveWatchdogOk));
        Assert.Equal(BudgetReserveOutcome.DenyPaused, denied.Outcome);

        // Recover watchdog -> reservation succeeds again.
        healthy.Recover();
        var allowed = budget.Reserve(new("run-wd", "executor", "deepseek", "ds-1", "c1", "att-up", 100, 100,
            WatchdogOk: healthy.EffectiveWatchdogOk));
        Assert.Equal(BudgetReserveOutcome.AllowReserve, allowed.Outcome);
    }

    [Fact]
    public void CA24_RoundReadOnlyView_MissingEvidence_PauseAndResumeReview()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 25, 16, 0, 0, TimeSpan.Zero));
        var goLedger = new GoLedger(root, "owner-view", clock);
        var budget = new CrossRoleBudgetLedger(goLedger);
        budget.ConfigureRun(new CrossRoleBudgetCap("run-v", MaxRequests: 4, MaxTokens: 4000));
        var wd = new RoundWatchdog("run-v", new WatchdogPolicy(), clock);
        var summary = budget.GetSummary("run-v");

        // No evidence explicitly says "缺证据".
        var view0 = wd.BuildReadOnlyView(summary, [new("t-1", "executor", "inFlight", "op-1")], null, ["exec-1"], ["rev-1"]);
        Assert.Equal("缺证据", view0.LatestEvidenceLabel);
        Assert.True(view0.CanDispatchPaidRequest);

        // Human pause blocks new claims & requests and blocks in-flight return from starting next action.
        wd.PauseByHuman();
        var pausedView = wd.BuildReadOnlyView(summary, [new("t-1", "executor", "inFlight", "op-1")], null, ["exec-1"], ["rev-1"]);
        Assert.False(pausedView.CanClaimNewWork);
        Assert.False(pausedView.CanDispatchPaidRequest);
        Assert.False(pausedView.InFlightReturnMayStartNextAction);

        // Expired permissions block auto-resume.
        var expiredReview = wd.EvaluateResume(summary, null, ["executor"], true, true, clock.Now.AddMinutes(-1));
        Assert.False(expiredReview.CanResume);
        Assert.Contains("PERMISSIONS_EXPIRED", expiredReview.BlockReasons);
        Assert.False(wd.TryResume(expiredReview));

        // Valid config + valid permissions + budget allow resume.
        var validReview = wd.EvaluateResume(summary, null, ["executor"], true, true, clock.Now.AddMinutes(30));
        Assert.True(validReview.CanResume);
        Assert.True(wd.TryResume(validReview));
    }

    [Fact]
    public async Task CA25_CA26_MeetingRoomDogfoodA_StrictBlindIsolation_And_FullLoop()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 25, 16, 0, 0, TimeSpan.Zero));
        // Any leak into blind context MUST throw BLIND_CONTEXT_LEAK.
        Assert.Throws<DeskError>(() => MeetingRoomDogfoodA.EnforceBlindIsolation(new("t", "entry", ["s"], HasIssueConclusion: true)));
        Assert.Throws<DeskError>(() => MeetingRoomDogfoodA.EnforceBlindIsolation(new("t", "entry", ["s"], HasAuthorLogs: true)));
        Assert.Throws<DeskError>(() => MeetingRoomDogfoodA.EnforceBlindIsolation(new("t", "entry", ["s"], HasFixDiff: true)));
        Assert.Throws<DeskError>(() => MeetingRoomDogfoodA.EnforceBlindIsolation(new("t", "entry", ["s"], HasPersistentMemory: true)));
        Assert.Throws<DeskError>(() => MeetingRoomDogfoodA.EnforceBlindIsolation(new("t", "entry", ["s"], HasPriorSession: true)));

        var report = await MeetingRoomDogfoodA.RunEndToEndAsync(
            Path.Combine(root, "dogfood-a"),
            clock,
            new("检查上一场 10:00 结束时 10:10 能否预订会议室", "meeting-room-entry", ["synthetic-rule-10min"]));

        Assert.Equal("机制已验（M9-A）、真实狗粮（M9-B）未验", report.VerificationLabel);
        Assert.False(report.RealDogfoodVerified);
        Assert.True(report.BlindIsolationVerified);
        Assert.Equal(1, report.DuplicateFindingsCollapsed);
        Assert.True(report.DisconnectRecovered);
        Assert.True(report.WrongCandidateRejected);
        Assert.True(report.FixedCandidatePassed);
        Assert.True(report.HumanAdopted);
    }

    [Fact]
    public void CA27_CA28_CA29_CapabilityLedger_RevokeDoesNotRestoreOnRebuild_And_ShadowCostLedger()
    {
        var snapshot = MakeSnapshot();
        var ledger = new CapabilityLedger(1, "ai.longe.workbench");
        var submitted = ledger.SubmitCandidate("skill-gap-check", "1.0.0", "m9-a", "owner-1", "project-only",
            Wire.Hash(Wire.Utf8.GetBytes("skill-body")));
        Assert.True(submitted.RequiresR13AmendmentForBundledCatalog);

        // Cannot approve before independent verification or by self-approval.
        Assert.Throws<DeskError>(() => ledger.ApproveCandidate("skill-gap-check", "1.0.0", "owner-1", false));
        ledger.RecordIndependentVerification("skill-gap-check", "1.0.0", true);
        Assert.Throws<DeskError>(() => ledger.ApproveCandidate("skill-gap-check", "1.0.0", "owner-1", true));
        ledger.ApproveCandidate("skill-gap-check", "1.0.0", "owner-1", false);

        var (_, activeBefore) = ledger.Discover(snapshot);
        Assert.Single(activeBefore);
        ledger.RegisterAuthoritativeFact(new CapabilityGraphNode("task:t1", "task", "meeting-room", "rev1"),
            new CapabilityGraphEdge("task:t1", "cap:skill-gap-check@1.0.0", "used"));
        var graphBefore = ledger.RebuildGraph(snapshot);
        Assert.False(graphBefore.CanGrantAuthority);
        Assert.Contains(graphBefore.Nodes, n => n.NodeId == "cap:skill-gap-check@1.0.0");
        Assert.False(CapabilityLedger.CanGraphEdgeGrantAuthority(graphBefore.Edges[0]));

        // Revoke -> new discovery excludes it, old auth cannot be reused, rebuild NEVER restores it!
        ledger.Revoke("skill-gap-check", "1.0.0", "regression_found");
        var (_, activeAfter) = ledger.Discover(snapshot);
        Assert.Empty(activeAfter);
        Assert.False(ledger.CanReuseAuthorization("skill-gap-check", "1.0.0"));
        var graphAfter = ledger.RebuildGraph(snapshot);
        Assert.DoesNotContain(graphAfter.Nodes, n => n.NodeId == "cap:skill-gap-check@1.0.0");

        // Zero-real-spend heterogeneous/shadow cost ledger.
        var cost = new HeterogeneousShadowCostLedger();
        Assert.Throws<DeskError>(() => cost.Record(new("exp-1", "single_model", "local", "m1",
            SmartRoutingDisabled: false, AcceptedOutput: true, 100, 0, 10, 5, 1000, 0.01m)));
        Assert.Throws<DeskError>(() => cost.Record(new("exp-1", "single_model", "local", "m1",
            SmartRoutingDisabled: true, AcceptedOutput: true, 100, 0, 10, 5, 1000, 0.01m, ActualSpend: 1m)));

        cost.Record(new("exp-1", "single_model", "local", "m1", true, false, 400, 200, 15, 20, 2000, 0.02m));
        Assert.Throws<DeskError>(() => cost.Record(new("exp-1", "single_model", "local", "m2", true, true, 300, 0, 10, 10, 1500, 0.01m)));
        cost.Record(new("exp-1", "single_model", "local", "m1", true, true, 300, 0, 10, 10, 1500, 0.02m));
        cost.Record(new("exp-1", "heterogeneous", "mock-b", "m2", true, true, 250, 0, 8, 8, 1200, 0.01m));

        var singleSum = cost.Summarize("exp-1", "single_model");
        var heteroSum = cost.Summarize("exp-1", "heterogeneous");
        Assert.Equal(0m, singleSum.ActualSpend);
        Assert.Equal(0m, singleSum.RealRevenue);
        Assert.Equal(900, singleSum.TotalTokensIncludingRetries);
        Assert.Equal(0.04m, singleSum.EstimatedShadowCostPerAcceptedOutput);
        Assert.Equal(0.01m, heteroSum.EstimatedShadowCostPerAcceptedOutput);
    }
}
