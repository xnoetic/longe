namespace Longe.Agent;

// R-21..R-25, D-33. Formal-verified explicit state machines and decision gates for 六辔 Agent.
// Every function here matches formal/Formal/Liupei.lean 1-to-1 and is exhaustively replayed
// by Formal.Replay.Tests.LiupeiFormalVectorTests.
internal enum ExecutorKind { Longe, Liupei }
internal enum EvidenceZone { Fact, Hypothesis }
internal enum EvidenceAcceptance { ProvenFact, CheckRequired, Rejected }
internal enum KernelStatus { Active, ContrastOnly, Unwired, ResearchOnly }
internal enum RouteOutcome { Entered, MissingSignal, UnwiredKernel, ResearchOnly }
internal enum RemedyClass { TiaoHou, BingYao, FuYi, TongGuan, CongShi, HoldForEvidence, Outside }
internal enum ContrastPick { PickA, PickB }
internal enum ReframeState { Initial, Reframed, Exhausted, BlockedUnknown }
internal enum RollbackState { NotRequired, Verified, Unverified }
internal enum VerificationVerdict { Rejected, PendingReceipt, Unverified, PendingReview, Passed }
internal enum DraftGateDecision { ReadOnly, AllowDraft, DeniedScope, DeniedAuthority, DeniedRollbackUnverified }

internal static class LiupeiDecisions
{
    // R-22. Formal.Liupei.acceptEvidence
    public static EvidenceAcceptance AcceptEvidence(EvidenceZone zone, bool hasVerifiedOrTestable) =>
        (zone, hasVerifiedOrTestable) switch
        {
            (EvidenceZone.Fact, true) => EvidenceAcceptance.ProvenFact,
            (EvidenceZone.Fact, false) => EvidenceAcceptance.Rejected,
            (EvidenceZone.Hypothesis, true) => EvidenceAcceptance.CheckRequired,
            (EvidenceZone.Hypothesis, false) => EvidenceAcceptance.Rejected,
            _ => throw new InvalidDataException("Unknown evidence zone."),
        };

    // R-21. Formal.Liupei.routeKernel
    public static RouteOutcome RouteKernel(KernelStatus status, bool hasTable) =>
        status switch
        {
            KernelStatus.ResearchOnly => RouteOutcome.ResearchOnly,
            KernelStatus.Unwired => RouteOutcome.UnwiredKernel,
            KernelStatus.Active => hasTable ? RouteOutcome.Entered : RouteOutcome.MissingSignal,
            KernelStatus.ContrastOnly => hasTable ? RouteOutcome.Entered : RouteOutcome.MissingSignal,
            _ => throw new InvalidDataException("Unknown kernel status."),
        };

    // R-23. Formal.Liupei.evaluateLegislation
    public static RemedyClass EvaluateLegislation(
        bool criticalUnknown, bool envDeviated, bool abnormalOverride,
        bool singleTunable, bool dualConflict, bool equivalentPath) =>
        criticalUnknown ? RemedyClass.HoldForEvidence :
        envDeviated ? RemedyClass.TiaoHou :
        abnormalOverride ? RemedyClass.BingYao :
        singleTunable ? RemedyClass.FuYi :
        dualConflict ? RemedyClass.TongGuan :
        equivalentPath ? RemedyClass.CongShi :
        RemedyClass.Outside;

    // R-23. Formal.Liupei.contrastTieBreak
    public static ContrastPick ContrastTieBreak(
        bool sameCostAndPower, bool dualEnabled, bool aDual, bool bDual, bool groupD, bool swapBit) =>
        !sameCostAndPower ? ContrastPick.PickA :
        !dualEnabled ? ContrastPick.PickA :
        aDual == bDual ? ContrastPick.PickA :
        groupD ? (swapBit ? ContrastPick.PickB : ContrastPick.PickA) :
        aDual ? ContrastPick.PickA : ContrastPick.PickB;

    // R-24. Formal.Liupei.stepReframe
    public static ReframeState? StepReframe(
        ReframeState state, bool currentExhausted, bool hasAlternate, bool budgetOk, bool unknownOutcome) =>
        state switch
        {
            ReframeState.Exhausted or ReframeState.BlockedUnknown => null,
            ReframeState.Initial =>
                unknownOutcome ? ReframeState.BlockedUnknown :
                !currentExhausted ? ReframeState.Initial :
                hasAlternate && budgetOk ? ReframeState.Reframed :
                ReframeState.Exhausted,
            ReframeState.Reframed =>
                unknownOutcome ? ReframeState.BlockedUnknown :
                !currentExhausted ? ReframeState.Reframed :
                ReframeState.Exhausted,
            _ => throw new InvalidDataException("Unknown reframe state."),
        };

    // R-24. Formal.Liupei.evaluateRollback
    public static RollbackState EvaluateRollback(
        bool required, bool targetMatched, bool protectedChecked,
        bool stopReachable, bool isolationRecorded, bool reserveAvailable) =>
        !required ? RollbackState.NotRequired :
        targetMatched && protectedChecked && stopReachable && isolationRecorded && reserveAvailable
            ? RollbackState.Verified
            : RollbackState.Unverified;

    // R-25. Formal.Liupei.verifyNameDeedResult
    public static VerificationVerdict VerifyNameDeedResult(
        bool scopeViolated, bool versionMismatch, bool assertionFailed, bool rollbackUnverified,
        bool missingReceipt, bool checksIncomplete, bool reviewPending) =>
        scopeViolated || versionMismatch || assertionFailed || rollbackUnverified ? VerificationVerdict.Rejected :
        missingReceipt ? VerificationVerdict.PendingReceipt :
        checksIncomplete ? VerificationVerdict.Unverified :
        reviewPending ? VerificationVerdict.PendingReview :
        VerificationVerdict.Passed;

    // R-24, R-25. Formal.Liupei.draftGate
    public static DraftGateDecision DraftGate(
        bool writeRequested, bool editorEnabled, bool targetAuthorized,
        bool rollbackVerified, bool scopeViolated, bool kernelAbstained) =>
        !writeRequested ? DraftGateDecision.ReadOnly :
        scopeViolated ? DraftGateDecision.DeniedScope :
        !editorEnabled || !targetAuthorized ? DraftGateDecision.DeniedAuthority :
        kernelAbstained ? DraftGateDecision.ReadOnly :
        !rollbackVerified ? DraftGateDecision.DeniedRollbackUnverified :
        DraftGateDecision.AllowDraft;
}
