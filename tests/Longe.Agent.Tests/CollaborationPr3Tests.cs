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
            if (i > 1)
                Assert.True(healthy.Observe(ProgressEventKind.NewEvidence, i * 100 - 10, 10000,
                    progressReceipt: $"approval-{i}").CountsAsProgress);
            Assert.False(healthy.Observe(ProgressEventKind.SelfTickedTodo, i * 100, 10000).ShouldPauseNextPaidStep);
            Assert.True(healthy.Observe(ProgressEventKind.NewEvidence, i * 100 + 50, 10000,
                progressReceipt: $"event-{i}").CountsAsProgress);
            Assert.False(healthy.Observe(ProgressEventKind.NewEvidence, i * 100 + 50, 10000,
                progressReceipt: $"event-{i}").CountsAsProgress);
            Assert.False(healthy.Observe(ProgressEventKind.PendingApproval, i * 100 + 50, 10000).ShouldPauseNextPaidStep);
        }

        Assert.Equal(RoundLifecycleState.PausedByWatchdog, wd.Observe(ProgressEventKind.NewEvidence,
            350, 1000, progressReceipt: "late").RoundState);
        Assert.True(healthy.Observe(ProgressEventKind.NewEvidence, 1100, 10000,
            progressReceipt: "approval-done").CountsAsProgress);
        // Watchdog exits -> budget gate stays fail-closed!
        var goLedger = new GoLedger(root, "owner-wd", clock);
        var budget = new CrossRoleBudgetLedger(goLedger);
        budget.ConfigureRun(new CrossRoleBudgetCap("run-healthy", MaxRequests: 5, MaxTokens: 5000, FailClosedWhenWatchdogDown: true));
        healthy.MarkExited();
        var denied = healthy.Reserve(budget, new("run-healthy", "executor", "deepseek", "ds-1", "c1", "att-down", 100, 100,
            RoleAuthorized: true, WatchdogOk: true));
        Assert.Equal(BudgetReserveOutcome.DenyPaused, denied.Outcome);

        // Recover watchdog -> reservation succeeds again.
        healthy.Recover();
        var allowed = healthy.Reserve(budget, new("run-healthy", "executor", "deepseek", "ds-1", "c1", "att-up", 100, 100,
            RoleAuthorized: true, WatchdogOk: true));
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
        Assert.False(wd.TryResume(expiredReview, summary, true, true));
        var blocked = new CrossRoleReserveRequest("run-v", "executor", "local", "test", "c", "att", 10, 10, true, true);
        Assert.Equal(BudgetReserveOutcome.DenyPaused, wd.Reserve(budget, blocked).Outcome);
        var ownership = new WorkItemOwnership(Path.Combine(root, "leases"), "inst", clock);
        Assert.False(wd.Claim(ownership, "w", Wire.Digest("target"), "exec-1", true, TimeSpan.FromMinutes(1)).Accepted);
        var stale = wd.EvaluateResume(summary, null, ["executor"], true, true, clock.Now.AddMinutes(1));
        clock.Now = clock.Now.AddMinutes(2);
        Assert.False(wd.TryResume(stale, summary, true, true));
        var revoked = wd.EvaluateResume(summary, null, ["executor"], true, true, clock.Now.AddMinutes(1));
        Assert.False(wd.TryResume(revoked, summary, true, false));
        var changed = wd.EvaluateResume(summary, null, ["executor"], true, true, clock.Now.AddMinutes(1));
        Assert.False(wd.TryResume(changed, summary with { RemainingTokens = 0 }, true, true));
        Assert.Throws<DeskError>(() => wd.BuildReadOnlyView(summary with { RunId = "other" }, [], null, [], []));

        // Valid config + valid permissions + budget allow resume.
        var validReview = wd.EvaluateResume(summary, null, ["executor"], true, true, clock.Now.AddMinutes(30));
        Assert.True(validReview.CanResume);
        Assert.True(wd.TryResume(validReview, summary, true, true));
        Assert.False(wd.TryResume(validReview, summary, true, true));
        Assert.True(wd.Claim(ownership, "w", Wire.Digest("target"), "exec-1", true, TimeSpan.FromMinutes(1)).Accepted);
        Assert.Equal(BudgetReserveOutcome.AllowReserve, wd.Reserve(budget, blocked).Outcome);
        wd.PauseByHuman();
        var beforeStop = wd.EvaluateResume(budget.GetSummary("run-v"), null, ["executor"], true, true, clock.Now.AddMinutes(30));
        wd.StopByHuman();
        Assert.False(wd.TryResume(beforeStop, budget.GetSummary("run-v"), true, true));
        Assert.False(wd.InFlightReturnMayStartNextAction);
        Assert.Equal(ChargeStepOutcome.ToSettled, budget.Settle("att", "rcpt", 5, 10));
        Assert.Equal(BudgetReserveOutcome.DenyPaused, wd.Reserve(budget, blocked with { AttemptId = "next" }).Outcome);
        Assert.Equal(RoundLifecycleState.StoppedByHuman, wd.State);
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
            MeetingRoomDogfoodA.SyntheticInput(), bundle => bundle.AssertionsPassed);

        Assert.Equal("机制已验（M9-A）、真实狗粮（M9-B）未验", report.VerificationLabel);
        Assert.False(report.RealDogfoodVerified);
        Assert.True(report.BlindIsolationVerified);
        Assert.Equal(1, report.DuplicateFindingsCollapsed);
        Assert.True(report.DisconnectRecovered);
        Assert.True(report.WrongCandidateRejected);
        Assert.True(report.FixedCandidatePassed);
        Assert.True(report.SimulatedAdoption);
        Assert.Equal(2, report.SessionIds.Distinct().Count());
        Assert.Equal(3, report.Findings.Select(f => f.Category).Distinct().Count());
        Assert.Single(report.Findings, f => f.Reproduced && f.Category == FindingCategory.TrueDefect);
        Assert.Equal(5L, report.ScriptStepsUsed);
        Assert.Equal("acceptance_suite_frozen", report.ExecutedSteps[0]);
        Assert.Equal(MeetingRoomDogfoodA.FreezeAcceptanceSuite().SuiteDigest, report.SuiteDigest);
        var work = Assert.Single(Directory.GetDirectories(Path.Combine(root, "dogfood-a")));
        Assert.Equal(report.CandidateDigest, Wire.Hash(Wire.Read(Path.Combine(work, "candidate.txt"), 128)));
        var persisted = System.Text.Json.JsonSerializer.Deserialize<EvidenceBundle>(
            Wire.Read(Path.Combine(work, "evidence.json"), 8192), Wire.Json);
        Assert.Equal(report.EvidenceBundleDigest, persisted!.ComputeDigest());
    }

    [Fact]
    public async Task CA26_ScriptCannotAlterTheSuiteOrDecideForTheOwner()
    {
        var input = MeetingRoomDogfoodA.SyntheticInput();
        Assert.Throws<DeskError>(() => MeetingRoomDogfoodA.EnforceBlindIsolation(input with
        {
            AllowedSyntheticInputs = ["synthetic-rule-10min", "history-retrieval"]
        }));
        Assert.Throws<DeskError>(() => MeetingRoomDogfoodA.EnforceBlindIsolation(input with
        {
            TaskPrompt = input.TaskPrompt + " author log"
        }));
        var suite = MeetingRoomDogfoodA.FreezeAcceptanceSuite();
        Assert.Throws<DeskError>(() => MeetingRoomDogfoodA.VerifyAgainstSuite(suite with { Cases = [] },
            MeetingRoomDogfoodA.FixedCandidateCanBook));
        suite.Cases[0].ExpectedAllowed = false;
        Assert.Throws<DeskError>(() => MeetingRoomDogfoodA.VerifyAgainstSuite(suite, MeetingRoomDogfoodA.BuggyCanBook));
        var existing = Path.Combine(root, "isolated-worktree");
        OwnerOnlyPath.EnsureDirectory(existing);
        var path = Path.Combine(existing, "candidate.txt");
        Wire.Write(path, Wire.Utf8.GetBytes("previous"), true);
        Assert.Throws<DeskError>(() => MeetingRoomDogfoodA.ReviewCandidate(
            MeetingRoomDogfoodA.FreezeAcceptanceSuite(), path, Wire.Digest("changed")));
        var declined = await MeetingRoomDogfoodA.RunEndToEndAsync(root, TimeProvider.System, input, _ => false);
        Assert.False(declined.SimulatedAdoption);
        Assert.Equal("simulated_decline", declined.ExecutedSteps.Last());
        Assert.Equal("previous", Wire.Utf8.GetString(Wire.Read(path, 128)));
        var denied = await Assert.ThrowsAsync<DeskError>(() => MeetingRoomDogfoodA.RunEndToEndAsync(
            root, TimeProvider.System, input, _ => throw new InvalidOperationException("no adoption"), maxScriptSteps: 3));
        Assert.Equal("SCRIPT_BUDGET", denied.Code);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MeetingRoomDogfoodA.RunEndToEndAsync(
            root, TimeProvider.System, input, _ => true, ct: new CancellationToken(true)));
        var substituted = await MeetingRoomDogfoodA.RunEndToEndAsync(Path.Combine(root, "swap"),
            TimeProvider.System, input, _ =>
            {
                var run = Assert.Single(Directory.GetDirectories(Path.Combine(root, "swap")));
                Wire.Write(Path.Combine(run, "candidate.txt"), Wire.Utf8.GetBytes("gap>=11"));
                return true;
            });
        Assert.False(substituted.SimulatedAdoption);
    }

    [Fact]
    public void CA27_CA28_CA29_CapabilityLedger_RevokeDoesNotRestoreOnRebuild_And_ShadowCostLedger()
    {
        var snapshot = MakeSnapshot();
        var ledger = new CapabilityLedger(1, "ai.longe.workbench");
        var submitted = ledger.SubmitCandidate("skill-gap-check", "1.0.0", "m9-a", "owner-1", "project-only",
            Wire.Hash(Wire.Utf8.GetBytes("skill-body")));
        Assert.True(submitted.RequiresR13AmendmentForBundledCatalog);

        var authority = new CapabilityAuthority(snapshot, "ai.longe.workbench", "project-only",
            new HashSet<string>(StringComparer.Ordinal) { submitted.ContentDigest },
            new HashSet<string>(StringComparer.Ordinal) { "task:t1" });
        var baseline = new EvidenceBaseline(submitted.ContentDigest, Wire.Digest("input"), "perm-v1",
            "local", "verify-skill", ["bad-version"]);
        var evidence = EvidenceBundle.Seal("b1", baseline.CandidateSha, baseline.InputDigest,
            baseline.PermissionRevision, baseline.Environment, baseline.ExecutedScope,
            [new("bad-version", true, "DENIED")], true, [], Wire.Digest("ok"), 0);
        Assert.Throws<DeskError>(() => ledger.SubmitCandidate("skill-gap-check", "1.0.0", "another-source",
            "owner-2", "project-only", Wire.Digest("replacement")));
        Assert.Throws<DeskError>(() => ledger.ApproveCandidate("skill-gap-check", "1.0.0", "owner-2"));
        Assert.Throws<DeskError>(() => ledger.RecordIndependentVerification("skill-gap-check", "1.0.0",
            "owner-1", evidence, baseline));
        Assert.False(ledger.RecordIndependentVerification("skill-gap-check", "1.0.0", "reviewer", evidence,
            baseline with { CandidateSha = Wire.Digest("other") }).IndependentRegressionPassed);
        Assert.Throws<DeskError>(() => ledger.ApproveCandidate("skill-gap-check", "1.0.0", "owner-2"));
        Assert.True(ledger.RecordIndependentVerification("skill-gap-check", "1.0.0", "reviewer",
            evidence, baseline).IndependentRegressionPassed);
        Assert.Throws<DeskError>(() => ledger.ApproveCandidate("skill-gap-check", "1.0.0", "owner-1"));
        Assert.Throws<DeskError>(() => ledger.ApproveCandidate("skill-gap-check", "1.0.0", "reviewer"));
        ledger.ApproveCandidate("skill-gap-check", "1.0.0", "owner-2");

        Assert.Single(ledger.Discover(authority).AvailableCandidates);
        Assert.Empty(ledger.Discover(authority with { Scope = "another-project" }).AvailableCandidates);
        Assert.Throws<DeskError>(() => ledger.Discover(authority with { PackageId = "another-app" }));
        Assert.Throws<DeskError>(() => ledger.Discover(authority with { Snapshot = snapshot with { Generation = 2 } }));
        Assert.Throws<DeskError>(() => ledger.Discover(authority with { Snapshot = snapshot with
        {
            Capabilities = snapshot.Capabilities with
            {
                ToolCalling = new(CapabilityAvailability.Available, VerificationStatus.Failed)
            }
        } }));
        Assert.Throws<DeskError>(() => ledger.RegisterAuthoritativeFact(
            new("cap:skill-gap-check@1.0.0", "task", "forged", "rev1")));
        ledger.RegisterAuthoritativeFact(new CapabilityGraphNode("task:t1", "task", "meeting-room", "rev1"),
            new CapabilityGraphEdge("task:t1", "cap:skill-gap-check@1.0.0", "used"));
        var graphBefore = ledger.RebuildGraph(authority);
        Assert.False(graphBefore.CanGrantAuthority);
        Assert.Contains(graphBefore.Nodes, n => n.NodeId == "cap:skill-gap-check@1.0.0");
        Assert.False(CapabilityLedger.CanGraphEdgeGrantAuthority(graphBefore.Edges[0]));

        var hidden = ledger.RebuildGraph(authority with { VisibleFactIds = new HashSet<string>() });
        Assert.DoesNotContain(hidden.Nodes, n => n.NodeId == "task:t1");
        Assert.DoesNotContain(hidden.Edges, e => e.FromId == "task:t1" || e.ToId == "task:t1");
        var removed = authority with { AuthorizedContentDigests = new HashSet<string>() };
        Assert.Empty(ledger.RebuildGraph(removed).Edges);
        Assert.False(ledger.CanReuseAuthorization(removed, "skill-gap-check", "1.0.0"));

        // Revoke -> new discovery excludes it, old auth cannot be reused, rebuild NEVER restores it!
        ledger.Revoke("skill-gap-check", "1.0.0", "regression_found");
        var (_, activeAfter) = ledger.Discover(authority);
        Assert.Empty(activeAfter);
        Assert.False(ledger.CanReuseAuthorization(authority, "skill-gap-check", "1.0.0"));
        var graphAfter = ledger.RebuildGraph(authority);
        Assert.DoesNotContain(graphAfter.Nodes, n => n.NodeId == "cap:skill-gap-check@1.0.0");

        Assert.Empty(graphAfter.Edges);
        Assert.Throws<DeskError>(() => ledger.RecordIndependentVerification("skill-gap-check", "1.0.0",
            "reviewer", evidence, baseline));

        // Zero-real-spend heterogeneous/shadow cost ledger.
        var cost = new HeterogeneousShadowCostLedger();
        Assert.Throws<DeskError>(() => cost.Record(new("exp-1", "single_model", "local", "m1",
            SmartRoutingDisabled: false, AcceptedOutput: true, 100, 0, 10, 5, 1000, 0.01m)));
        Assert.Throws<DeskError>(() => cost.Record(new("exp-1", "single_model", "local", "m1",
            SmartRoutingDisabled: true, AcceptedOutput: true, 100, 0, 10, 5, 1000, 0.01m, ActualSpend: 1m)));

        Assert.Throws<DeskError>(() => cost.Record(new("exp-1", "single_model", "local", "m1", true,
            true, -1, 0, 0, 0, 0, 0m)));
        Assert.Null(cost.Summarize("exp-1", "single_model").EstimatedShadowCostPerAcceptedOutput);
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
        var changed = new ShadowCostEntry("exp-1", "heterogeneous", "mock-c", "m3", true,
            false, 10, 0, 1, 1, 20, 0.01m);
        cost.Record(changed, switchAuthorized: true);
        cost.Record(changed);
        Assert.Throws<DeskError>(() => cost.Record(changed with { ProviderId = "mock-b", ModelId = "m2" }));
    }
}
