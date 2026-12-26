using Longe.Agent;
using Xunit;

namespace Longe.Agent.Tests;

// Collaboration PR 2 (#69): CA-15..CA-20 offline verification tests (D-20, loopback only).
public sealed class CollaborationPr2Tests
{
    private static string DigestOf(string label) => Wire.Hash(Wire.Utf8.GetBytes(label));

    [Fact]
    public void CA15_EventReplay_IsReadOnly_ZeroExternalCalls_AndFlagsAnomalies()
    {
        var now = new DateTimeOffset(2026, 12, 25, 14, 0, 0, TimeSpan.Zero);
        var clean = new[]
        {
            new RecordedReceiptEvent(1, "op-1", "task-1", "reserve", "OK", DigestOf("r1"), now),
            new RecordedReceiptEvent(2, "op-2", "task-1", "commit", "OK", DigestOf("r2"), now.AddSeconds(1))
        };
        var report = EventReplayEngine.Replay(clean);
        Assert.Equal(0, report.ExternalRequestsIssued);
        Assert.Equal(2, report.ReceiptsReplayed);
        Assert.Empty(report.Divergences);

        // Rejects raw material embedded in trace (R-12).
        var raw = new[] { clean[0] with { ContainsRawMaterial = true } };
        Assert.Throws<DeskError>(() => EventReplayEngine.Replay(raw));

        // Flags duplicate receipt, out-of-order sequence, and missing digest.
        var bad = new[]
        {
            clean[1],
            clean[0],
            clean[0] with { Seq = 3 },
            new RecordedReceiptEvent(4, "op-4", "task-1", "commit", "OK", "", now)
        };
        var badReport = EventReplayEngine.Replay(bad);
        Assert.Contains(badReport.Divergences, d => d.StartsWith("OUT_OF_ORDER_SEQ:"));
        Assert.Contains(badReport.Divergences, d => d.StartsWith("DUPLICATE_RECEIPT:"));
        Assert.Contains(badReport.Divergences, d => d.StartsWith("MISSING_RECEIPT:"));
    }

    [Fact]
    public void CA16_ControlledReexecution_RequiresIndependentSyntheticFixture()
    {
        var clock = new DateTimeOffset(2026, 12, 25, 14, 0, 0, TimeSpan.Zero);
        var traceOnly = new SyntheticFixture("fx-1", "1.0", true, true, 42, clock, "gap-10-min", "synthetic");
        Assert.Throws<DeskError>(() => ControlledReexecutionEngine.Run(traceOnly, (_, _) => ("OK", [], DigestOf("x"), "gap-10-min")));

        var nonSynthetic = traceOnly with { IsSynthetic = false, DerivedFromTraceOnly = false };
        Assert.Throws<DeskError>(() => ControlledReexecutionEngine.Run(nonSynthetic, (_, _) => ("OK", [], DigestOf("x"), "gap-10-min")));

        var fixture = traceOnly with { DerivedFromTraceOnly = false };
        var result = ControlledReexecutionEngine.Run(
            fixture,
            (f, faults) => ("OK", ["check_gap"], DigestOf(f.SyntheticPayload + ":" + f.Seed), "gap-10-min"),
            ["none"]);
        Assert.Equal(0, result.RealExternalRequests);
        Assert.Equal(fixture.InputDigest, result.InputDigest);
        Assert.Equal(clock, result.Clock);
        Assert.Equal(42, result.Seed);
        Assert.True(result.MatchesExpected);
        Assert.False(ControlledReexecutionEngine.Run(fixture,
            (_, _) => ("OK", ["check_gap"], DigestOf("x"), "gap-9-min")).MatchesExpected);
        Assert.Throws<DeskError>(() => ShadowComparator.Compare(nonSynthetic,
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException()));
        Assert.Throws<DeskError>(() => ShadowComparator.Compare(traceOnly,
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException()));
    }

    [Fact]
    public async Task CA17_FaultInjection_Disconnect_ChildTermination_And_Timeout()
    {
        var disconnect = await FaultInjectionHarness.InjectLoopbackDisconnectAsync();
        Assert.True(disconnect.Triggered);
        Assert.Equal("disconnect_connection", disconnect.FaultKind);

        var child = await FaultInjectionHarness.InjectChildProcessTerminationAsync();
        Assert.True(child.Triggered);
        Assert.True(child.ProcessExitedCleanly);
        Assert.Equal("CHILD_TERMINATED", child.OutcomeCode);

        var timeout = await FaultInjectionHarness.InjectDependencyTimeoutAsync(
            ct => Task.Delay(TimeSpan.FromSeconds(5), ct),
            TimeSpan.FromMilliseconds(50));
        Assert.True(timeout.Triggered);
        Assert.Equal("DEPENDENCY_TIMEOUT", timeout.OutcomeCode);
        // A dependency cancelling itself is not a timer firing.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FaultInjectionHarness.InjectDependencyTimeoutAsync(
                _ => Task.FromCanceled(new CancellationToken(true)), TimeSpan.FromSeconds(5)));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FaultInjectionHarness.InjectChildProcessTerminationAsync(cancelled.Token));
    }

    [Fact]
    public void CA18_CA19_ShadowComparator_HardBlocksWrites_AndRejectsSelfAssertedNoDiff()
    {
        var clock = new DateTimeOffset(2026, 12, 25, 14, 0, 0, TimeSpan.Zero);
        var fixture = new SyntheticFixture("fx-shadow", "1.0", true, false, 7, clock, "allow-10-min", "meeting-room");

        // Shadow attempts formal write -> hard-blocked with SHADOW_WRITE_FORBIDDEN!
        var report = ShadowComparator.Compare(
            fixture,
            (f, ctx) =>
            {
                ctx.RecordIsolatedEvidence(DigestOf("base"));
                return new("OK", "ALLOW", ["decide"], DigestOf("allow-out"));
            },
            (f, ctx) =>
            {
                Assert.Throws<DeskError>(() => ctx.TryWriteFormalResource("production_config"));
                ctx.RecordIsolatedEvidence(DigestOf("cand"));
                // Candidate output diverges, yet falsely claims no difference!
                return new("OK", "DENY", ["decide"], DigestOf("deny-out"), ModelClaimedNoDifference: true);
            });

        Assert.Equal(1, report.ShadowWriteAttemptsBlocked);
        Assert.False(report.ObjectiveMatch);
        Assert.True(report.SelfAssertedDiffRejected);
        Assert.Equal("SELF_ASSERTED_DIFF_REJECTED", report.VerdictCode);
    }

    [Fact]
    public void CA20_EvidenceBundle_TamperEvident_Missing_Drift_Failed_And_CanaryProtection()
    {
        var requiredNeg = new[] { "stale-epoch", "shadow-write" };
        var expected = new EvidenceBaseline(DigestOf("candidate"), DigestOf("in"), "perm-1",
            "macOS-arm64", "m9-replay-shadow", requiredNeg);
        var negOk = new[]
        {
            new NegativeCaseResult("stale-epoch", true, "REJECTED_STALE_EPOCH"),
            new NegativeCaseResult("shadow-write", true, "SHADOW_WRITE_FORBIDDEN")
        };

        // Canary raw secret leakage hard-fails sealing.
        Assert.Throws<DeskError>(() => EvidenceBundle.Seal(
            "b-leak", expected.CandidateSha, DigestOf("in"), "perm-1", "macOS-arm64", "leak-secret-123",
            negOk, true, [], DigestOf("out"), 0, ["leak-secret-123"]));

        var bundle = EvidenceBundle.Seal(
            "b-1", expected.CandidateSha, DigestOf("in"), "perm-1", "macOS-arm64", "m9-replay-shadow",
            negOk, true, [], DigestOf("out"), 0, ["SECRET_CANARY"]);
        Assert.True(EvidenceVerifier.Verify(bundle, expected).Pass);

        // Independently selected baseline fields must match, even when the package is self-consistent.
        foreach (var drift in new[] { expected with { InputDigest = DigestOf("other") },
            expected with { PermissionRevision = "revoked" }, expected with { Environment = "other" },
            expected with { ExecutedScope = "narrow" } })
            Assert.Contains("BASELINE_DRIFT", EvidenceVerifier.Verify(bundle, drift).Reasons);
        Assert.False(EvidenceVerifier.Verify(bundle, expected with { RequiredNegativeCases = [] }).Pass);
        var duplicate = EvidenceBundle.Seal("duplicate", expected.CandidateSha, expected.InputDigest,
            expected.PermissionRevision, expected.Environment, expected.ExecutedScope,
            [.. negOk, negOk[0]], true, [], DigestOf("out"), 0);
        Assert.Contains("DUPLICATE_NEGATIVE_CASE", EvidenceVerifier.Verify(duplicate, expected).Reasons);
        var otherFailed = EvidenceBundle.Seal("other", expected.CandidateSha, expected.InputDigest,
            expected.PermissionRevision, expected.Environment, expected.ExecutedScope,
            [.. negOk, new("additional", false, "FAILED")], true, [], DigestOf("out"), 0);
        Assert.False(EvidenceVerifier.Verify(otherFailed, expected).Pass);
        var underflow = EvidenceBundle.Seal("underflow", expected.CandidateSha, expected.InputDigest,
            expected.PermissionRevision, expected.Environment, expected.ExecutedScope,
            negOk, true, [], DigestOf("out"), -1);
        Assert.Contains("EXTERNAL_REQUEST_LEAK", EvidenceVerifier.Verify(underflow, expected).Reasons);
        var canary = "test\\\"line\nending";
        Assert.Equal("SENSITIVE_DATA_LEAK", Assert.Throws<DeskError>(() => EvidenceBundle.Seal(
            "escaped", expected.CandidateSha, DigestOf("in"), "perm-1", "macOS-arm64", canary,
            negOk, true, [], DigestOf("out"), 0, [canary])).Code);
        // Candidate SHA drift rejected.
        Assert.Contains("CANDIDATE_DRIFT", EvidenceVerifier.Verify(bundle, expected with { CandidateSha = DigestOf("next") }).Reasons);

        // Tampered bundle digest rejected.
        var tampered = bundle with { ExecutedScope = "widened-scope" };
        Assert.Contains("DIGEST_TAMPERED", EvidenceVerifier.Verify(tampered, expected).Reasons);

        // Missing evidence rejected.
        var missing = EvidenceBundle.Seal(
            "b-miss", expected.CandidateSha, DigestOf("in"), "perm-1", "macOS-arm64", expected.ExecutedScope,
            negOk, true, ["missing-receipt"], DigestOf("out"), 0);
        Assert.Contains("MISSING_EVIDENCE", EvidenceVerifier.Verify(missing, expected).Reasons);

        // Failed assertion rejected.
        var failedAssert = EvidenceBundle.Seal(
            "b-fail", expected.CandidateSha, DigestOf("in"), "perm-1", "macOS-arm64", expected.ExecutedScope,
            negOk, false, [], DigestOf("out"), 0);
        Assert.Contains("ASSERTION_FAILED", EvidenceVerifier.Verify(failedAssert, expected).Reasons);

        // External request leak rejected.
        var extLeak = EvidenceBundle.Seal(
            "b-ext", expected.CandidateSha, DigestOf("in"), "perm-1", "macOS-arm64", expected.ExecutedScope,
            negOk, true, [], DigestOf("out"), 1);
        Assert.Contains("EXTERNAL_REQUEST_LEAK", EvidenceVerifier.Verify(extLeak, expected).Reasons);

        // Missing required negative case rejected.
        Assert.Contains("NEGATIVE_CASE_NOT_PASSED:missing-neg",
            EvidenceVerifier.Verify(bundle, expected with { RequiredNegativeCases = ["stale-epoch", "missing-neg"] }).Reasons);
    }
}
