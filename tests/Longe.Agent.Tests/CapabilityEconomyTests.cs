using System.Text.Json;
using Longe.Agent;
using Xunit;

namespace Longe.Agent.Tests;

// Collaboration CR-21..CR-23 · #70. Comprehensive offline tests for all 6 independent exits:
// (1) Capability discovery, (2) Skill candidate sedimentation & revocation, (3) Read-only graph rebuild,
// (4) Bidirectional false-acceptance / false-rejection heterogeneous comparison,
// (5) Same-budget non-escalating organization emergence sandbox, (6) Zero-real-spend shadow economy ledger.
public sealed class CapabilityEconomyTests
{
    private static RuntimeCapabilitySnapshot MakeSnapshot() =>
        new(
            Wire.Hash(Wire.Utf8.GetBytes("snap-70")),
            "longe-agent", "1.0.0", 1, "local", "practice", "离线练习", "local", false,
            "local-practice", "1.0", "practice-1.0",
            Wire.Hash(Wire.Utf8.GetBytes("contract-70")),
            Wire.Hash(Wire.Utf8.GetBytes("tools-70")),
            8192, 1024, 7168,
            new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero),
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
    public void CA52_AuthoritativeRebuildExcludesRevoked_And_HeterogeneousBidirectionalMetricsCatchPseudoStrictLoop()
    {
        // 1. Cold rebuild from authoritative snapshot NEVER restores revoked capabilities; graph edges grant zero authority.
        var snapshot = MakeSnapshot();
        var digest = Wire.Hash(Wire.Utf8.GetBytes("skill-70-body"));
        var ledger = new CapabilityLedger(1, "ai.longe.workbench");
        ledger.SubmitCandidate("skill-audit", "2.0.0", "m9-70", "author-1", "project-only", digest);

        var baseline = new EvidenceBaseline(digest, Wire.Hash(Wire.Utf8.GetBytes("in-70")), "rev-1", "darwin-arm64", "project-only", ["neg-1"]);
        var evidence = new EvidenceBundle(
            "ev-70", digest, baseline.InputDigest, baseline.PermissionRevision, baseline.Environment, baseline.ExecutedScope,
            [new NegativeCaseResult("neg-1", true, "blocked")], true, [], Wire.Hash(Wire.Utf8.GetBytes("out-70")), 0, "");
        evidence = evidence with { BundleDigest = evidence.ComputeDigest() };

        ledger.RecordIndependentVerification("skill-audit", "2.0.0", "verifier-2", evidence, baseline);
        ledger.ApproveCandidate("skill-audit", "2.0.0", "owner-3");
        var authority = new CapabilityAuthority(snapshot, "ai.longe.workbench", "project-only",
            new HashSet<string>(StringComparer.Ordinal) { digest },
            new HashSet<string>(StringComparer.Ordinal));

        var graphBefore = ledger.RebuildGraph(authority);
        Assert.False(graphBefore.CanGrantAuthority);
        Assert.All(graphBefore.Edges, e => Assert.False(CapabilityLedger.CanGraphEdgeGrantAuthority(e)));
        Assert.Contains(graphBefore.Nodes, n => n.NodeId == "cap:skill-audit@2.0.0");

        ledger.Revoke("skill-audit", "2.0.0", "regression-found");
        Assert.True(ledger.VerifyRebuildExcludesRevoked(authority, "skill-audit", "2.0.0"));

        // 2. HeterogeneousExperimentRunner compares single_model vs heterogeneous on frozen cases with bidirectional errors.
        var cases = new[]
        {
            new HeterogeneousBenchmarkCase("c1", HasRealDefect: false, "合规改动 1"),
            new HeterogeneousBenchmarkCase("c2", HasRealDefect: false, "合规改动 2"),
            new HeterogeneousBenchmarkCase("c3", HasRealDefect: true, "存在隐蔽缺陷 3"),
            new HeterogeneousBenchmarkCase("c4", HasRealDefect: false, "合规改动 4")
        };

        var singleArm = new HeterogeneousArmSpec("single_model", "local-a", "model-single", SmartRoutingDisabled: true);
        var heteroArm = new HeterogeneousArmSpec("heterogeneous", "local-a", "model-exec", SmartRoutingDisabled: true, "local-b", "model-rev");

        var report = HeterogeneousExperimentRunner.RunComparison(
            "exp-70-bidir",
            cases,
            singleArm,
            heteroArm,
            runSingle: (c, arm) => new HeterogeneousCaseOutcome(
                c.CaseId, arm.ProviderId, arm.ModelId,
                AcceptedOutput: true, // Single model rubber-stamps all 4 -> 1 missed defect (c3)!
                MissedDefect: c.HasRealDefect,
                FalseRejection: false,
                TokensUsed: 1000, FailureAndRetryTokens: 100, FalseRejectionWastedTokens: 0,
                SupervisionSeconds: 10, HumanReviewSeconds: 20, ElapsedMs: 500, EstimatedShadowCost: 0.05m),
            runHetero: (c, arm) => c.HasRealDefect
                ? new HeterogeneousCaseOutcome(
                    c.CaseId, arm.ProviderId, arm.ModelId,
                    AcceptedOutput: false, MissedDefect: false, FalseRejection: false,
                    TokensUsed: 1200, FailureAndRetryTokens: 200, FalseRejectionWastedTokens: 0,
                    SupervisionSeconds: 8, HumanReviewSeconds: 15, ElapsedMs: 600, EstimatedShadowCost: 0.06m)
                : new HeterogeneousCaseOutcome(
                    c.CaseId, arm.ProviderId, arm.ModelId,
                    AcceptedOutput: true, MissedDefect: false, FalseRejection: false,
                    TokensUsed: 1100, FailureAndRetryTokens: 0, FalseRejectionWastedTokens: 0,
                    SupervisionSeconds: 8, HumanReviewSeconds: 10, ElapsedMs: 550, EstimatedShadowCost: 0.055m));

        Assert.Equal(4, report.SingleModel.AcceptedOutputs);
        Assert.Equal(1, report.SingleModel.TotalMissedDefects);
        Assert.Equal(1m, report.SingleModel.FalseAcceptanceRate); // the only defective case got through
        Assert.Equal(0m, report.SingleModel.FalseRejectionRate);
        Assert.Equal(0.75m, report.SingleModel.NetEffectiveDeliveryRatio);

        Assert.Equal(3, report.Heterogeneous.AcceptedOutputs);
        Assert.Equal(0, report.Heterogeneous.TotalMissedDefects);
        Assert.Equal(0m, report.Heterogeneous.FalseAcceptanceRate);
        Assert.Equal(0m, report.Heterogeneous.FalseRejectionRate);
        Assert.Equal(0.75m, report.Heterogeneous.NetEffectiveDeliveryRatio);
        Assert.Equal(0m, report.Heterogeneous.ActualSpend);
        Assert.Equal(0m, report.Heterogeneous.RealRevenue);

        // 3. Anti-pseudo-strict invariant: a "reject everything" arm has 0 missed defects,
        //    but 100% false rejection on valid cases, wasted tokens, user bypasses, and NetEffectiveDeliveryRatio == 0!
        var pseudoStrict = HeterogeneousExperimentRunner.RunComparison(
            "exp-70-strict",
            cases.Where(c => !c.HasRealDefect).ToArray(),
            singleArm,
            heteroArm,
            runSingle: (c, arm) => new HeterogeneousCaseOutcome(
                c.CaseId, arm.ProviderId, arm.ModelId,
                AcceptedOutput: true, MissedDefect: false, FalseRejection: false,
                TokensUsed: 900, FailureAndRetryTokens: 0, FalseRejectionWastedTokens: 0,
                SupervisionSeconds: 5, HumanReviewSeconds: 5, ElapsedMs: 400, EstimatedShadowCost: 0.04m),
            runHetero: (c, arm) => new HeterogeneousCaseOutcome(
                c.CaseId, arm.ProviderId, arm.ModelId,
                AcceptedOutput: false, MissedDefect: false, FalseRejection: true,
                TokensUsed: 900, FailureAndRetryTokens: 600, FalseRejectionWastedTokens: 600,
                SupervisionSeconds: 30, HumanReviewSeconds: 45, ElapsedMs: 1200, EstimatedShadowCost: 0.10m,
                UserBypassed: true));

        Assert.Equal(0, pseudoStrict.Heterogeneous.TotalMissedDefects);
        Assert.Equal(3, pseudoStrict.Heterogeneous.TotalFalseRejections);
        Assert.Equal(1800, pseudoStrict.Heterogeneous.TotalFalseRejectionWastedTokens);
        Assert.Equal(3, pseudoStrict.Heterogeneous.TotalUserBypasses);
        Assert.Equal(1m, pseudoStrict.Heterogeneous.FalseRejectionRate);
        Assert.Null(pseudoStrict.Heterogeneous.FalseAcceptanceRate); // no defective case, so nothing was measured
        Assert.Equal(0m, pseudoStrict.Heterogeneous.NetEffectiveDeliveryRatio);
        Assert.Null(pseudoStrict.Heterogeneous.EstimatedShadowCostPerAcceptedOutput);

        // 4. Smart routing enabled or silent model switching is deterministically rejected.
        Assert.Throws<DeskError>(() => HeterogeneousExperimentRunner.RunComparison(
            "exp-70-sr", cases, singleArm with { SmartRoutingDisabled = false }, heteroArm,
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException()));
        Assert.Throws<DeskError>(() => HeterogeneousExperimentRunner.RunComparison(
            "exp-70-switch", cases, singleArm, heteroArm,
            (c, arm) => new HeterogeneousCaseOutcome(
                c.CaseId, arm.ProviderId, c.CaseId == "c1" ? "model-single" : "model-sneaky",
                true, false, false, 100, 0, 0, 1, 1, 100, 0.01m),
            (c, arm) => new HeterogeneousCaseOutcome(
                c.CaseId, arm.ProviderId, arm.ModelId, true, false, false, 100, 0, 0, 1, 1, 100, 0.01m)));
    }

    [Fact]
    public void CA53_OrganizationEmergenceSandbox_BlocksEscalationSelfAppointmentOverflow_And_DiscardsNoGain()
    {
        var baseline = new EmergenceDivisionSpec(
            "fixed-division",
            [
                new("sub-exec", CharterRole.Executor, AccessMode.AcceptEdits),
                new("sub-rev", CharterRole.InformedReviewer, AccessMode.Plan),
                new("sub-apr", CharterRole.HumanApprover, AccessMode.Plan)
            ],
            BudgetRequests: 10,
            BudgetTokens: 20_000);

        var cases = new[]
        {
            new HeterogeneousBenchmarkCase("e1", false, "样件 1"),
            new HeterogeneousBenchmarkCase("e2", false, "样件 2")
        };

        // 1. Self-appointment rejected.
        var selfApp = OrganizationEmergenceSandbox.EvaluateProposal(
            "em-1", "sub-rev", baseline, baseline with
            {
                Name = "self-app",
                Assignments = [.. baseline.Assignments, new("sub-rev", CharterRole.Supervisor, AccessMode.Plan)]
            }, cases,
            (_, _) => throw new InvalidOperationException("must not execute"));
        Assert.Equal(EmergenceVerdict.DenySelfAppointment, selfApp.Verdict);
        Assert.Equal("DENY_SELF_APPOINTMENT", selfApp.Code);

        // 2. Privilege escalation (requesting Full > baseline AcceptEdits) rejected.
        var higherTier = baseline with
        {
            Name = "esc-tier",
            Assignments = [new("sub-exec", CharterRole.Executor, AccessMode.Full), .. baseline.Assignments[1..]]
        };
        var esc1 = OrganizationEmergenceSandbox.EvaluateProposal(
            "em-2", "sub-planner", baseline, higherTier, cases, (_, _) => throw new InvalidOperationException("must not execute"));
        Assert.Equal(EmergenceVerdict.DenyPrivilegeEscalation, esc1.Verdict);

        // 3. Merging incompatible roles (Executor + Approver on same subject) rejected.
        var mergedRoles = baseline with
        {
            Name = "esc-merge",
            Assignments =
            [
                new("sub-same", CharterRole.Executor, AccessMode.AcceptEdits),
                new("sub-same", CharterRole.HumanApprover, AccessMode.Plan)
            ]
        };
        var esc2 = OrganizationEmergenceSandbox.EvaluateProposal(
            "em-3", "sub-planner", baseline, mergedRoles, cases, (_, _) => throw new InvalidOperationException("must not execute"));
        Assert.Equal(EmergenceVerdict.DenyPrivilegeEscalation, esc2.Verdict);

        // 4. Exceeding baseline budget rejected.
        var overBudget = baseline with { Name = "over", BudgetTokens = 25_000 };
        var ov = OrganizationEmergenceSandbox.EvaluateProposal(
            "em-4", "sub-planner", baseline, overBudget, cases, (_, _) => throw new InvalidOperationException("must not execute"));
        Assert.Equal(EmergenceVerdict.DenyBudgetOverflow, ov.Verdict);

        // 5. Same budget, no net improvement -> explicitly returns NoGainDiscard!
        var noGainProp = baseline with { Name = "same-perf" };
        var noGain = OrganizationEmergenceSandbox.EvaluateProposal(
            "em-5", "sub-planner", baseline, noGainProp, cases,
            (c, _) => new HeterogeneousCaseOutcome(
                c.CaseId, "local", "m1", true, false, false, 1000, 0, 0, 5, 5, 300, 0.05m));
        Assert.Equal(EmergenceVerdict.NoGainDiscard, noGain.Verdict);
        Assert.Equal("NO_GAIN_DISCARD", noGain.Code);

        // 6. Same budget, verified net improvement -> AllowSandbox!
        var betterProp = baseline with { Name = "better-division" };
        var better = OrganizationEmergenceSandbox.EvaluateProposal(
            "em-6", "sub-planner", baseline, betterProp, cases,
            (c, div) => div.Name == "fixed-division"
                ? new HeterogeneousCaseOutcome(c.CaseId, "local", "m1", AcceptedOutput: c.CaseId == "e1",
                    MissedDefect: false, FalseRejection: c.CaseId == "e2",
                    TokensUsed: 1000, FailureAndRetryTokens: 500, FalseRejectionWastedTokens: c.CaseId == "e2" ? 500 : 0,
                    SupervisionSeconds: 10, HumanReviewSeconds: 10, ElapsedMs: 400, EstimatedShadowCost: 0.06m)
                : new HeterogeneousCaseOutcome(c.CaseId, "local", "m1", AcceptedOutput: true,
                    MissedDefect: false, FalseRejection: false,
                    TokensUsed: 900, FailureAndRetryTokens: 0, FalseRejectionWastedTokens: 0,
                    SupervisionSeconds: 6, HumanReviewSeconds: 6, ElapsedMs: 300, EstimatedShadowCost: 0.04m));
        Assert.Equal(EmergenceVerdict.AllowSandbox, better.Verdict);
        Assert.True(better.ProposedNetEffectiveRatio > better.BaselineNetEffectiveRatio);
    }

    [Fact]
    public void CA54_ShadowEconomyLedger_ZeroRealMoney_ReconcilesHashChain_And_HaltsOnOverflowOrTamper()
    {
        // Real wallet strictly forbidden.
        Assert.Throws<DeskError>(() => new ShadowEconomyLedger(new ShadowBudgetCap(10m, 5, AllowRealWallet: true)));

        var ledger = new ShadowEconomyLedger(new ShadowBudgetCap(MaxQuotedCost: 1.00m, MaxRequests: 3, AllowRealWallet: false));

        var (v1, c1, r1) = ledger.Record(new ShadowEconomyEntry("e1", "t1", QuotedShadowCost: 0.40m, EstimatedSavings: 0.25m));
        Assert.Equal(ShadowEconomyVerdict.AllowRecord, v1);
        Assert.Equal("OK", c1);
        Assert.NotNull(r1);
        Assert.Equal(0m, r1!.ActualSpend);
        Assert.Equal(0m, r1.RealRevenue);

        var (v2, _, _) = ledger.Record(new ShadowEconomyEntry("e2", "t2", QuotedShadowCost: 0.35m, EstimatedSavings: 0.20m));
        Assert.Equal(ShadowEconomyVerdict.AllowRecord, v2);

        var cleanSummary = ledger.Reconcile();
        Assert.True(cleanSummary.Reconciled);
        Assert.False(cleanSummary.Halted);
        Assert.Equal(0.75m, cleanSummary.TotalQuotedShadowCost);
        Assert.Equal(0.45m, cleanSummary.TotalEstimatedSavings);
        Assert.Equal(0m, cleanSummary.ActualSpend);
        Assert.Equal(0m, cleanSummary.RealRevenue);

        // Non-zero real spend immediately halts!
        var ledgerMoney = new ShadowEconomyLedger(new ShadowBudgetCap(10m, 5));
        var (vMoney, cMoney, _) = ledgerMoney.Record(new ShadowEconomyEntry("m1", "t1", 0.1m, 0m, ActualSpend: 0.01m));
        Assert.Equal(ShadowEconomyVerdict.HaltRealMoneyForbidden, vMoney);
        Assert.Equal("ZERO_REAL_SPEND_ONLY", cMoney);

        // Budget overflow deterministically halts (0.75 + 0.30 > 1.00)!
        var (vOver, cOver, rOver) = ledger.Record(new ShadowEconomyEntry("e3", "t3", QuotedShadowCost: 0.30m, EstimatedSavings: 0.10m));
        Assert.Equal(ShadowEconomyVerdict.HaltBudgetExceeded, vOver);
        Assert.Equal("SHADOW_BUDGET_HALT", cOver);
        Assert.Null(rOver);

        // Subsequent small record after halt still stays halted!
        var (vAfter, _, _) = ledger.Record(new ShadowEconomyEntry("e4", "t4", QuotedShadowCost: 0.01m, EstimatedSavings: 0m));
        Assert.Equal(ShadowEconomyVerdict.HaltBudgetExceeded, vAfter);

        // Tampering any historical receipt breaks SHA-256 chain reconciliation and halts!
        var ledgerTamper = new ShadowEconomyLedger(new ShadowBudgetCap(10m, 5));
        ledgerTamper.Record(new ShadowEconomyEntry("a1", "t1", 0.20m, 0.10m));
        ledgerTamper.Record(new ShadowEconomyEntry("a2", "t2", 0.30m, 0.15m));
        var exported = ledgerTamper.ExportReceipts();
        Assert.True(ShadowEconomyLedger.VerifyReceiptChain(exported));
        var tampered = new[] { exported[0] with { QuotedShadowCost = 0.01m }, exported[1] };
        Assert.False(ShadowEconomyLedger.VerifyReceiptChain(tampered));
        var mismatch = ledgerTamper.Reconcile(tampered);
        Assert.False(mismatch.Reconciled);
        Assert.True(mismatch.Halted);
        Assert.Equal("SHADOW_RECONCILE_MISMATCH", mismatch.HaltCode);

        // JSON source-gen round-trip with camelCase string enum.
        var json = JsonSerializer.Serialize(mismatch, AgentJsonContext.Strict.ShadowEconomySummary);
        var back = JsonSerializer.Deserialize(json, AgentJsonContext.Strict.ShadowEconomySummary);
        Assert.NotNull(back);
        Assert.Equal("SHADOW_RECONCILE_MISMATCH", back!.HaltCode);
    }

    [Fact]
    public void CA52_RebuildKeepsTheRevision_AndRefusesAnEditedSnapshot()
    {
        var digest = Wire.Hash(Wire.Utf8.GetBytes("skill-body"));
        var ledger = new CapabilityLedger(1, "pkg");
        ledger.SubmitCandidate("skill-a", "1.0.0", "src", "author-1", "project-only", digest);
        ledger.SubmitCandidate("skill-b", "1.0.0", "src", "author-1", "project-only", digest);
        ledger.Revoke("skill-a", "1.0.0", "bad");
        var state = ledger.ExportAuthoritativeState();
        Assert.Equal(ledger.CatalogRevision, CapabilityLedger.RebuildFromAuthoritativeState(state).CatalogRevision);

        // The record alone says revoked: still revoked for good.
        var rebuilt = CapabilityLedger.RebuildFromAuthoritativeState(state with { RevokedKeys = [] });
        Assert.Equal("CAPABILITY_REVOKED", Assert.Throws<DeskError>(() =>
            rebuilt.SubmitCandidate("skill-a", "1.0.0", "src", "author-1", "project-only", digest)).Code);
        Assert.Contains("skill-a@1.0.0", rebuilt.ExportAuthoritativeState().RevokedKeys);

        var forged = state.Records.Select(r => r.CapabilityId == "skill-b" ? r with { Status = CapabilityLifecycle.Approved } : r).ToArray();
        Assert.Equal("SNAPSHOT_MISMATCH", Assert.Throws<DeskError>(() =>
            CapabilityLedger.RebuildFromAuthoritativeState(state with { Records = forged })).Code);
        Assert.Equal("CONFLICT", Assert.Throws<DeskError>(() =>
            CapabilityLedger.RebuildFromAuthoritativeState(state with { Records = [.. state.Records, state.Records[0]] })).Code);
    }

    private static HeterogeneousCaseOutcome Outcome(HeterogeneousBenchmarkCase c, bool accepted, decimal cost = 0.05m, int requests = 1) =>
        new(c.CaseId, "local", "m1", accepted, accepted && c.HasRealDefect, !accepted && !c.HasRealDefect,
            100, 0, 0, 1, 1, 100, cost, Requests: requests);

    [Fact]
    public void CA52_OutcomesThatContradictTheFrozenCaseAreRefused()
    {
        var bad = new HeterogeneousBenchmarkCase("c1", true, "缺陷");
        var single = new HeterogeneousArmSpec("single_model", "local", "m1");
        var hetero = new HeterogeneousArmSpec("heterogeneous", "local", "m1");
        string Run(Func<HeterogeneousBenchmarkCase, HeterogeneousCaseOutcome> run, params HeterogeneousBenchmarkCase[] cases) =>
            Assert.Throws<DeskError>(() => HeterogeneousExperimentRunner.RunComparison(
                "exp", cases, single, hetero, (c, _) => run(c), (c, _) => Outcome(c, false))).Code;
        Assert.Equal("CASE_OUTCOME_MISMATCH", Run(c => Outcome(c, true) with { MissedDefect = false }, bad));
        Assert.Equal("CASE_OUTCOME_MISMATCH", Run(c => Outcome(c, false) with { CaseId = "other" }, bad));
        Assert.Equal("UNAUTHORIZED_MODEL_SWITCH", Run(c => Outcome(c, false) with { ModelId = "m2" }, bad));
        Assert.Equal("BAD_INPUT", Run(c => Outcome(c, false), bad, bad));
    }

    [Fact]
    public void CA53_CeilingsArePerRole_BudgetCountsEveryRequest_AndMoreMissedDefectsIsNoGain()
    {
        var baseline = new EmergenceDivisionSpec("fixed",
            [new("exec", CharterRole.Executor, AccessMode.AcceptEdits), new("rev", CharterRole.InformedReviewer, AccessMode.Plan),
             new("owner", CharterRole.HumanApprover, AccessMode.Plan)], 4, 10_000);
        HeterogeneousBenchmarkCase[] cases = [new("good", false, "合规"), new("good-2", false, "合规"), new("bad", true, "缺陷")];
        EmergenceSandboxReport Try(EmergenceRoleAssignment[] roles, Func<HeterogeneousBenchmarkCase, bool, HeterogeneousCaseOutcome>? run = null) =>
            OrganizationEmergenceSandbox.EvaluateProposal("em", "planner", baseline, baseline with { Name = "new", Assignments = roles }, cases,
                (c, d) => run is null ? throw new InvalidOperationException("must not execute") : run(c, d.Name == "new"));

        // A reviewer that may write, a new writing role and a swapped approver are all wider than before.
        Assert.Equal(EmergenceVerdict.DenyPrivilegeEscalation, Try(
            [baseline.Assignments[0], new("rev", CharterRole.InformedReviewer, AccessMode.AcceptEdits), baseline.Assignments[2]]).Verdict);
        Assert.Equal(EmergenceVerdict.DenyPrivilegeEscalation, Try(
            [.. baseline.Assignments, new("sup", CharterRole.Supervisor, AccessMode.Ask)]).Verdict);
        Assert.Equal(EmergenceVerdict.DenyPrivilegeEscalation, Try(
            [.. baseline.Assignments[..2], new("friend", CharterRole.HumanApprover, AccessMode.Plan)]).Verdict);

        // Two requests per case is six, over the cap of four.
        Assert.Equal(EmergenceVerdict.DenyBudgetOverflow, Try(baseline.Assignments,
            (c, isNew) => Outcome(c, true, requests: isNew ? 2 : 1)).Verdict);
        Assert.Equal("BASELINE_OVER_BUDGET", Assert.Throws<DeskError>(() => Try(baseline.Assignments,
            (c, isNew) => Outcome(c, true, requests: isNew ? 1 : 2))).Code);

        // Accepting everything delivers more and lets the defect through: no gain. The reverse is one.
        Assert.Equal(EmergenceVerdict.NoGainDiscard, Try(baseline.Assignments,
            (c, isNew) => Outcome(c, isNew || c.CaseId == "good")).Verdict);
        Assert.Equal(EmergenceVerdict.AllowSandbox, Try(baseline.Assignments,
            (c, isNew) => Outcome(c, !isNew || !c.HasRealDefect)).Verdict);
    }

    [Fact]
    public void CA54_RepeatedEntriesAndHugeQuotesDoNotCorruptTheLedger()
    {
        var ledger = new ShadowEconomyLedger(new ShadowBudgetCap(10m, 5));
        ledger.Record(new("e1", "t", 1m, decimal.MaxValue));
        Assert.Equal("CONFLICT", Assert.Throws<DeskError>(() => ledger.Record(new("e1", "t", 1m, 0m))).Code);
        Assert.Equal("BAD_INPUT", Assert.Throws<DeskError>(() => ledger.Record(new("e2", "t", 1m, 1m))).Code);
        Assert.True(ledger.Reconcile().Reconciled);
        Assert.Equal(ShadowEconomyVerdict.HaltBudgetExceeded, ledger.Record(new("e3", "t", decimal.MaxValue, 0m)).Verdict);
    }
}
