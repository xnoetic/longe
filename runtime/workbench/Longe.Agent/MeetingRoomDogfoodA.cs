using Longe.LocalStorage;

namespace Longe.Agent;

// Collaboration CR-20 · D-20 · D-105 · #68 (M9-A ONLY).
// Offline scripted model & synthetic "meeting room 10-minute exact gap" dogfood loop.
// Proves blind isolation, dedup, disconnect recovery, bad-candidate rejection, and human adoption.
// Does NOT prove M9-B real dogfood tasks — MUST remain labelled "机制已验（M9-A）、真实狗粮（M9-B）未验".

[System.Text.Json.Serialization.JsonConverter(typeof(FindingCategoryJson))]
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
    bool SimulatedAdoption,
    string[] SessionIds,
    ReproFinding[] Findings,
    string CandidateDigest,
    string SuiteDigest,
    long ScriptStepsUsed,
    string EvidenceBundleDigest,
    string[] ExecutedSteps);

internal static class MeetingRoomDogfoodA
{
    internal const string StatusLabel = "机制已验（M9-A）、真实狗粮（M9-B）未验";

    // Only the frozen synthetic fixture is admissible. The caller cannot smuggle
    // extra author material through a second input, the task or the entry point.
    internal static BlindTestContext SyntheticInput() =>
        new("检查上一场 10:00 结束时 10:10 能否预订会议室", "meeting-room-entry", ["synthetic-rule-10min"]);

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
        var expected = SyntheticInput();
        if (ctx.TaskPrompt != expected.TaskPrompt || ctx.ProductEntry != expected.ProductEntry ||
            ctx.AllowedSyntheticInputs is not { Length: 1 } ||
            !ctx.AllowedSyntheticInputs.SequenceEqual(expected.AllowedSyntheticInputs, StringComparer.Ordinal))
            throw new DeskError("BLIND_CONTEXT_LEAK:unexpected_input");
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
        var digest = Wire.Digest(cases.Select(c => new M9MeetingCase(c.Item1, c.Item2, c.Item3, c.Item4, c.Item5)).ToArray());
        return new(digest, cases);
    }

    internal static bool VerifyAgainstSuite(FrozenMeetingRoomSuite suite, Func<int, int, int, bool> rule)
    {
        var frozen = FreezeAcceptanceSuite();
        if (suite.SuiteDigest != frozen.SuiteDigest || suite.Cases is not { Length: > 0 } ||
            !suite.Cases.SequenceEqual(frozen.Cases)) throw new DeskError("ACCEPTANCE_DRIFT");
        // Execute the verifier's copy even if the submitted array is subsequently mutated.
        return frozen.Cases.Select(c => rule(c.EndMin, c.StartMin, c.GapMin) == c.ExpectedAllowed).ToArray().All(v => v);
    }

    private sealed class BlindSession
    {
        internal string SessionId { get; } = Wire.Id();

        internal ReproFinding[] Experience(BlindTestContext input, FindingCategory note)
        {
            EnforceBlindIsolation(input);
            var findings = new List<ReproFinding>();
            if (!BuggyCanBook(600, 610, 10))
                findings.Add(new(SessionId, "exact-10min-rejected", FindingCategory.TrueDefect,
                    "10:00 end -> 10:10 start", true));
            findings.Add(note == FindingCategory.Preference
                ? new(Wire.Id(), "button-wording", note, "label style", false)
                : new(Wire.Id(), "tz-dst-claim", note, "no fixture", false));
            return [.. findings];
        }
    }

    private static bool RejectsLeak(BlindTestContext ctx)
    {
        try { EnforceBlindIsolation(ctx); }
        catch (DeskError e) when (e.Code.StartsWith("BLIND_CONTEXT_LEAK", StringComparison.Ordinal)) { return true; }
        return false;
    }

    internal static bool ReviewCandidate(FrozenMeetingRoomSuite suite, string path, string expectedDigest)
    {
        var bytes = Wire.Read(path, 128);
        if (Wire.Hash(bytes) != expectedDigest) throw new DeskError("CANDIDATE_DRIFT");
        var review = new InformedReviewContext(SyntheticInput().TaskPrompt, "exact-10min-rejected",
            "change the comparison at the lower bound", Wire.Utf8.GetString(bytes));
        // The small, closed rule language never executes arbitrary fixture text.
        return review.CandidateCode switch
        {
            "gap>10" => VerifyAgainstSuite(suite, BuggyCanBook),
            "gap>=11" => VerifyAgainstSuite(suite, WrongCandidateCanBook),
            "gap>=10" => VerifyAgainstSuite(suite, FixedCandidateCanBook),
            _ => throw new DeskError("BAD_INPUT")
        };
    }

    internal static async Task<DogfoodAReport> RunEndToEndAsync(
        string tempStoreDir,
        TimeProvider clock,
        BlindTestContext blindCtx,
        Func<EvidenceBundle, bool> scriptedOwnerDecision,
        int maxScriptSteps = 5,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var suite = FreezeAcceptanceSuite();
        var steps = new List<string> { "acceptance_suite_frozen" };
        EnforceBlindIsolation(blindCtx);
        var blindInput = blindCtx with { AllowedSyntheticInputs = [.. blindCtx.AllowedSyntheticInputs] };
        var isolated = RejectsLeak(blindInput with { HasIssueConclusion = true }) &&
            RejectsLeak(blindInput with { HasAuthorLogs = true }) &&
            RejectsLeak(blindInput with { HasFixDiff = true }) &&
            RejectsLeak(blindInput with { HasPersistentMemory = true }) &&
            RejectsLeak(blindInput with { HasPriorSession = true });
        if (!isolated) throw new DeskError("BLIND_CONTEXT_LEAK");
        steps.Add("blind_isolation_checked");

        var run = Wire.Id();
        var work = Path.Combine(Wire.Absolute(tempStoreDir), run);
        OwnerOnlyPath.EnsureDirectory(work);
        var budget = new CrossRoleBudgetLedger(new GoLedger(work, "dogfood-a", clock));
        const long tokenCap = 100;
        budget.ConfigureRun(new(run, maxScriptSteps, tokenCap));
        var watchdog = new RoundWatchdog(run, new(), clock);
        // Fixed, synthetic units exercise the same atomic admission path with no network model.
        string Admit(string role, string conversation)
        {
            ct.ThrowIfCancellationRequested();
            var attempt = Wire.Id();
            var grant = watchdog.Reserve(budget, new(run, role, "local", "scripted", conversation,
                attempt, 1, 1, true, true));
            if (grant.Outcome != BudgetReserveOutcome.AllowReserve || grant.Replayed)
            {
                watchdog.StopByHuman("SCRIPT_BUDGET");
                throw new DeskError("SCRIPT_BUDGET");
            }
            return attempt;
        }
        void Settle(string attempt, string receipt)
        {
            if (budget.Settle(attempt, receipt, 1, 1) != ChargeStepOutcome.ToSettled)
                throw new DeskError("BUDGET");
            var observation = watchdog.Observe(ProgressEventKind.NewEvidence, budget.GetSummary(run).UsedTokens,
                tokenCap, progressReceipt: receipt);
            if (observation.ShouldPauseNextPaidStep || !observation.CountsAsProgress)
                throw new DeskError("NO_PROGRESS");
        }

        var sessions = new[] { new BlindSession(), new BlindSession() };
        var reports = new List<ReproFinding>();
        foreach (var session in sessions)
        {
            var attempt = Admit("blindTester", session.SessionId);
            var observations = session.Experience(blindInput with { AllowedSyntheticInputs = [.. blindInput.AllowedSyntheticInputs] },
                session == sessions[0] ? FindingCategory.Preference : FindingCategory.Unverified);
            reports.AddRange(observations);
            Settle(attempt, Wire.Digest(new M9Observations(session.SessionId, observations)));
        }
        var deduped = reports.DistinctBy(f => f.Signature, StringComparer.Ordinal).ToArray();
        var collapsed = reports.Count - deduped.Length;
        var reproduced = reports.Count(f => f.Category == FindingCategory.TrueDefect && f.Reproduced) == 2 &&
            !VerifyAgainstSuite(suite, BuggyCanBook) && collapsed == 1;
        if (!reproduced) throw new DeskError("MISSING_REPRO");
        steps.Add("blind_repro_and_dedup");

        var wrongAttempt = Admit("executor", run);
        var wrongPath = Path.Combine(work, "wrong.txt");
        var wrong = Wire.Utf8.GetBytes("gap>=11");
        Wire.Write(wrongPath, wrong, true);
        var wrongDigest = Wire.Hash(wrong);
        var wrongRejected = !ReviewCandidate(suite, wrongPath, wrongDigest);
        if (!wrongRejected) throw new DeskError("WRONG_CANDIDATE_ACCEPTED");
        Settle(wrongAttempt, wrongDigest);
        steps.Add("wrong_candidate_rejected");

        var fixedAttempt = Admit("executor", run);
        var candidatePath = Path.Combine(work, "candidate.txt");
        var candidate = Wire.Utf8.GetBytes("gap>=10");
        var candidateSha = Wire.Hash(candidate);
        var ownerRoot = Path.Combine(work, "locks");
        var ownership = new WorkItemOwnership(ownerRoot, "dogfood-a", clock);
        var scope = Wire.Digest("meeting-room-rule");
        const string workItem = "wi-meeting-10m";
        var (claimed, lease) = watchdog.Claim(ownership, workItem, scope, "exec-1", true, TimeSpan.FromMinutes(5));
        if (!claimed) throw new DeskError("CLAIM_DENIED");
        var request = new WriteAttemptRequest(workItem, scope, Wire.Id(), candidateSha, "exec-1", true, lease.Epoch);
        var published = 0;
        var disconnect = await FaultInjectionHarness.InjectLoopbackDisconnectAsync(ct, () =>
        {
            var result = ownership.CommitWrite(request, token =>
            {
                token.ThrowIfCancellationRequested();
                Wire.Write(candidatePath, candidate, true);
                published++;
                return Wire.Hash(Wire.Read(candidatePath, 128));
            }, ct);
            if (result.Outcome != WriteOutcome.Committed) throw new DeskError("COMMIT_FAILED");
        }).ConfigureAwait(false);
        var restarted = new WorkItemOwnership(ownerRoot, "dogfood-a", clock);
        var replay = restarted.CommitWrite(request, _ => throw new InvalidOperationException("duplicate publish"), ct);
        var recovered = disconnect.Triggered && published == 1 && replay.Outcome == WriteOutcome.Replayed &&
            replay.Receipt is { Status: "committed" } && replay.Receipt.ResultDigest == candidateSha;
        if (!recovered) throw new DeskError("MISSING_RECEIPT");
        Settle(fixedAttempt, candidateSha);
        steps.Add("disconnect_recovery_and_dedup");

        var reviewAttempt = Admit("informedReviewer", Wire.Id());
        var fixedPassed = ReviewCandidate(suite, candidatePath, candidateSha);
        var output = Wire.Digest(new M9MeetingResult(reproduced, wrongDigest, wrongRejected, candidateSha, fixedPassed, recovered));
        Settle(reviewAttempt, output);
        steps.Add("informed_twin_review");
        var baseline = new EvidenceBaseline(candidateSha, suite.SuiteDigest, "perm-m9a-v1",
            $"offline-{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}",
            "M9-A-synthetic-meeting-room", ["wrong-candidate-rejected", "blind-leak-blocked", "disconnect-recovered"]);
        var bundle = EvidenceBundle.Seal("dogfood-m9a-bundle", candidateSha, suite.SuiteDigest,
            baseline.PermissionRevision, baseline.Environment, baseline.ExecutedScope,
            [
                new("wrong-candidate-rejected", wrongRejected, "REJECTED"),
                new("blind-leak-blocked", isolated, "BLIND_ISOLATED"),
                new("disconnect-recovered", recovered, "RECOVERED")
            ],
            assertionsPassed: reproduced && fixedPassed, missingEvidence: [], outputDigest: output,
            externalRequests: 0);
        if (!EvidenceVerifier.Verify(bundle, baseline).Pass) throw new DeskError("MISSING_EVIDENCE");
        Wire.Write(Path.Combine(work, "evidence.json"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(bundle, Wire.Json), true);
        steps.Add("evidence_sealed");

        var gate = new ExecutableCharterGate(clock);
        var charter = new CharterDocument("ch-m9a", "1.0.0",
            [new("exec-1", [CharterRole.Executor]), new("owner-1", [CharterRole.HumanApprover])],
            ["candidate_code"], "owner-1", maxScriptSteps, tokenCap, candidateSha,
            suite.SuiteDigest, suite.SuiteDigest, clock.GetUtcNow().AddHours(1));
        ct.ThrowIfCancellationRequested();
        var adopt = scriptedOwnerDecision(bundle);
        ct.ThrowIfCancellationRequested();
        var approved = false;
        if (adopt)
        {
            var confirmed = gate.ConfirmViaTrustedUi(charter, adopt, charter.ComputeDigest(), "owner-1");
            var nowDigest = Wire.Hash(Wire.Read(candidatePath, 128));
            approved = gate.Evaluate(new(charter, confirmed, CharterSourceKind.TrustedUiCharter, "owner-1",
                CharterRole.HumanApprover, CharterAction.Approve, CharterResource.CandidateCode,
                nowDigest, suite.SuiteDigest, suite.SuiteDigest, HasEvidence: EvidenceVerifier.Verify(bundle, baseline).Pass,
                CandidateAuthorSubjectId: "exec-1")) == GateVerdict.Allow;
        }
        var summary = budget.GetSummary(run);
        if (approved)
            watchdog.Observe(ProgressEventKind.ScopeCompleted, summary.UsedTokens, tokenCap, progressReceipt: bundle.BundleDigest);
        else
            watchdog.StopByHuman("SIMULATED_DECLINE");
        steps.Add(approved ? "simulated_adoption" : "simulated_decline");
        return new(StatusLabel, false, isolated, collapsed, recovered, wrongRejected, fixedPassed, approved,
            sessions.Select(s => s.SessionId).ToArray(), deduped, candidateSha, suite.SuiteDigest, summary.UsedRequests,
            bundle.BundleDigest, [.. steps]);
    }
}
