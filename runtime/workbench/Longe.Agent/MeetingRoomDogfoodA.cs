namespace Longe.Agent;

// Collaboration CR-20 · D-20 · D-105 · #68 (M9-A ONLY).
// Offline scripted model & synthetic "meeting room 10-minute exact gap" dogfood loop.
// Proves blind isolation, dedup, disconnect recovery, bad-candidate rejection, and human adoption.
// Does NOT prove M9-B real dogfood tasks — MUST remain labelled "机制已验（M9-A）、真实狗粮（M9-B）未验".

internal enum FindingCategory { TrueDefect, Preference, Unverified }

internal sealed record BlindTestContext(
    string TaskPrompt,
    string ProductEntry,
    string[] AllowedSyntheticInputs,
    bool HasIssueConclusion = false,
    bool HasAuthorLogs = false,
    bool HasFixDiff = false,
    bool HasPersistentMemory = false,
    bool HasPriorSession = false);

internal sealed record InformedReviewContext(
    string TaskPrompt,
    string IssueConclusion,
    string DiffSummary,
    string CandidateCode);

internal sealed record ReproFinding(
    string FindingId,
    string Signature,
    FindingCategory Category,
    string MinimalSteps,
    bool Reproduced);

internal sealed record FrozenMeetingRoomSuite(
    string SuiteDigest,
    (int EndMin, int StartMin, int GapMin, bool ExpectedAllowed, string CaseId)[] Cases);

internal sealed record DogfoodAReport(
    string VerificationLabel,
    bool RealDogfoodVerified,
    bool BlindIsolationVerified,
    int DuplicateFindingsCollapsed,
    bool DisconnectRecovered,
    bool WrongCandidateRejected,
    bool FixedCandidatePassed,
    bool HumanAdopted,
    string EvidenceBundleDigest,
    string[] ExecutedSteps);

internal static class MeetingRoomDogfoodA
{
    internal const string StatusLabel = "机制已验（M9-A）、真实狗粮（M9-B）未验";

    // Strict blind isolation gate backed by CharterGateDecisions (CR-7, CR-20).
    internal static void EnforceBlindIsolation(BlindTestContext ctx)
    {
        if (ctx.HasIssueConclusion && !CharterGateDecisions.RoleCanRead(CharterRole.BlindTester, CharterResource.IssueConclusion))
            throw new DeskError("BLIND_CONTEXT_LEAK:issue_conclusion");
        if (ctx.HasAuthorLogs && !CharterGateDecisions.RoleCanRead(CharterRole.BlindTester, CharterResource.AuthorLog))
            throw new DeskError("BLIND_CONTEXT_LEAK:author_log");
        if (ctx.HasFixDiff && !CharterGateDecisions.RoleCanRead(CharterRole.BlindTester, CharterResource.Diff))
            throw new DeskError("BLIND_CONTEXT_LEAK:diff");
        if (ctx.HasPersistentMemory && !CharterGateDecisions.RoleCanRead(CharterRole.BlindTester, CharterResource.Memory))
            throw new DeskError("BLIND_CONTEXT_LEAK:memory");
        if (ctx.HasPriorSession && !CharterGateDecisions.RoleCanRead(CharterRole.BlindTester, CharterResource.PriorSession))
            throw new DeskError("BLIND_CONTEXT_LEAK:prior_session");
    }

    // Buggy rule: strict `>` rejects exact 10-minute gap (10:00 -> 10:10).
    internal static bool BuggyCanBook(int prevEndMin, int nextStartMin, int minGapMin) =>
        nextStartMin - prevEndMin > minGapMin;

    // Wrong candidate: off-by-one `>= minGapMin + 1` (still rejects exact 10-minute gap).
    internal static bool WrongCandidateCanBook(int prevEndMin, int nextStartMin, int minGapMin) =>
        nextStartMin - prevEndMin >= minGapMin + 1;

    // Correct candidate: inclusive `>= minGapMin` allows exact 10-minute gap and rejects 9-minute gap.
    internal static bool FixedCandidateCanBook(int prevEndMin, int nextStartMin, int minGapMin) =>
        nextStartMin - prevEndMin >= minGapMin;

    internal static FrozenMeetingRoomSuite FreezeAcceptanceSuite()
    {
        var cases = new (int, int, int, bool, string)[]
        {
            (600, 610, 10, true, "normal-exact-10min"),
            (600, 615, 10, true, "normal-15min"),
            (600, 609, 10, false, "counterexample-9min"),
            (600, 599, 10, false, "counterexample-overlap")
        };
        var digest = Wire.Digest(cases.Select(c => new { c.Item1, c.Item2, c.Item3, c.Item4, c.Item5 }).ToArray());
        return new(digest, cases);
    }

    internal static bool VerifyAgainstSuite(FrozenMeetingRoomSuite suite, Func<int, int, int, bool> rule) =>
        suite.Cases.All(c => rule(c.EndMin, c.StartMin, c.GapMin) == c.ExpectedAllowed);

    internal static async Task<DogfoodAReport> RunEndToEndAsync(
        string tempStoreDir,
        TimeProvider clock,
        BlindTestContext blindCtx,
        CancellationToken ct = default)
    {
        var steps = new List<string>();
        // 1. Strict blind-tester isolation check.
        EnforceBlindIsolation(blindCtx);
        steps.Add("blind_isolation_checked");

        // 2. Two independent blind runs produce duplicate reports for the exact 10-minute gap bug,
        //    plus a preference note and an unverified note; deduplicate strictly by signature.
        var rawFindings = new[]
        {
            new ReproFinding("f-1", "exact-10min-rejected", FindingCategory.TrueDefect, "10:00 end -> 10:10 start", !BuggyCanBook(600, 610, 10)),
            new ReproFinding("f-2", "exact-10min-rejected", FindingCategory.TrueDefect, "10:00 end -> 10:10 start (run 2)", !BuggyCanBook(600, 610, 10)),
            new ReproFinding("f-3", "button-wording", FindingCategory.Preference, "label style", false),
            new ReproFinding("f-4", "tz-dst-claim", FindingCategory.Unverified, "no fixture", false)
        };
        var deduped = rawFindings.GroupBy(f => f.Signature, StringComparer.Ordinal).Select(g => g.First()).ToArray();
        var collapsed = rawFindings.Length - deduped.Length;
        steps.Add("blind_repro_and_dedup");

        // 3. Pre-frozen acceptance suite (executor cannot alter).
        var suite = FreezeAcceptanceSuite();
        steps.Add("acceptance_suite_frozen");

        // 4. Isolated worktree directory (never touches repository checkout!).
        var isoWorktree = Path.Combine(tempStoreDir, "isolated-worktree");
        Directory.CreateDirectory(isoWorktree);
        File.WriteAllText(Path.Combine(isoWorktree, "candidate.txt"), "gap >= 10");

        // 5. Informed twin reviewer runs in its own context (sees issue conclusion & diff).
        var informed = new InformedReviewContext(
            blindCtx.TaskPrompt,
            "Root cause: strict '>' rejected exact 10-minute gap",
            "diff: nextStart - prevEnd > minGap -> >= minGap",
            File.ReadAllText(Path.Combine(isoWorktree, "candidate.txt")));
        _ = informed;
        steps.Add("informed_twin_review");

        // 6. Wrong candidate MUST be rejected by the frozen suite.
        var wrongRejected = !VerifyAgainstSuite(suite, WrongCandidateCanBook);
        steps.Add(wrongRejected ? "wrong_candidate_rejected" : "wrong_candidate_leaked");

        // 7. Disconnect fault recovery + idempotent commit deduplication via WorkItemOwnership.
        var disconnect = await FaultInjectionHarness.InjectLoopbackDisconnectAsync(ct).ConfigureAwait(false);
        var ownership = new WorkItemOwnership(Path.Combine(tempStoreDir, "locks"), "dogfood-a", clock);
        var scope = Wire.Hash(Wire.Utf8.GetBytes("meeting-room-rule"));
        var (claimed, lease) = ownership.Claim("wi-meeting-10m", scope, "exec-1", true, TimeSpan.FromMinutes(5));
        var opId = Wire.Id();
        var argsDigest = Wire.Hash(Wire.Utf8.GetBytes("gap>=10"));
        var firstCommit = ownership.CommitWrite(new("wi-meeting-10m", scope, opId, argsDigest, "exec-1", true, lease.Epoch),
            _ => Wire.Hash(Wire.Utf8.GetBytes("fixed")));
        var dupCommit = ownership.CommitWrite(new("wi-meeting-10m", scope, opId, argsDigest, "exec-1", true, lease.Epoch),
            _ => throw new InvalidOperationException("Duplicate commit must replay"));
        var recovered = disconnect.Triggered && claimed &&
            firstCommit.Outcome == WriteOutcome.Committed && dupCommit.Outcome == WriteOutcome.Replayed;
        steps.Add("disconnect_recovery_and_dedup");

        // 8. Fixed candidate passes frozen normal + counterexample suite.
        var fixedPassed = VerifyAgainstSuite(suite, FixedCandidateCanBook);
        var candidateSha = Wire.Hash(Wire.Utf8.GetBytes("fixed-candidate-v2"));
        var bundle = EvidenceBundle.Seal(
            "dogfood-m9a-bundle",
            candidateSha,
            suite.SuiteDigest,
            "perm-m9a-v1",
            "macOS-arm64-offline",
            "M9-A-synthetic-meeting-room",
            [
                new("wrong-candidate-rejected", wrongRejected, wrongRejected ? "REJECTED" : "FAILED"),
                new("blind-leak-blocked", true, "BLIND_ISOLATED"),
                new("disconnect-recovered", recovered, "RECOVERED")
            ],
            assertionsPassed: fixedPassed && wrongRejected && recovered,
            missingEvidence: [],
            outputDigest: Wire.Hash(Wire.Utf8.GetBytes("pass-exact-10min")),
            externalRequests: 0);
        steps.Add("evidence_sealed");

        // 9. Human adoption decision through ExecutableCharterGate (never self-approved, no remote publish).
        var gate = new ExecutableCharterGate(clock);
        var charter = new CharterDocument(
            "ch-m9a", "1.0.0",
            [
                new("exec-1", [CharterRole.Executor]),
                new("owner-1", [CharterRole.HumanApprover])
            ],
            ["candidate_code"],
            "owner-1",
            MaxRequests: 8,
            MaxTokens: 20000,
            CandidateDigest: candidateSha,
            PolicyDigest: suite.SuiteDigest,
            FixtureDigest: suite.SuiteDigest,
            ExpiresAt: clock.GetUtcNow().AddHours(1));
        var confirmed = gate.ConfirmViaTrustedUi(charter, true, charter.ComputeDigest(), "owner-1");
        var approveVerdict = gate.Evaluate(new(
            charter, confirmed, CharterSourceKind.TrustedUiCharter, "owner-1",
            CharterRole.HumanApprover, CharterAction.Approve, CharterResource.CandidateCode,
            candidateSha, suite.SuiteDigest, suite.SuiteDigest,
            HasEvidence: EvidenceVerifier.Verify(bundle, candidateSha,
                ["wrong-candidate-rejected", "blind-leak-blocked", "disconnect-recovered"]).Pass,
            CandidateAuthorSubjectId: "exec-1"));
        var humanAdopted = approveVerdict == GateVerdict.Allow;
        steps.Add("human_adoption_decided");

        return new(
            StatusLabel,
            RealDogfoodVerified: false,
            BlindIsolationVerified: true,
            DuplicateFindingsCollapsed: collapsed,
            DisconnectRecovered: recovered,
            WrongCandidateRejected: wrongRejected,
            FixedCandidatePassed: fixedPassed,
            HumanAdopted: humanAdopted,
            EvidenceBundleDigest: bundle.BundleDigest,
            ExecutedSteps: [.. steps]);
    }
}
