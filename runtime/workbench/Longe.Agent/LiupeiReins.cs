namespace Longe.Agent;

// R-34, R-36 §6, R-40, R-41, R-42 §2, R-43 (D-46, D-47, D-58). The decisions of 六辔 Agent batch 1A
// (read-only work). Every function matches formal/Formal/LiupeiReins.lean 1-to-1 and is exhaustively
// replayed by Formal.Replay.Tests.LiupeiReinsFormalVectorTests.
internal enum LiupeiTriage { NonEntry, Fixture, Ordinary, Loading }

internal enum LiupeiTool
{
    FindFiles, SearchText, ReadFile, ReadMaterial, RunHarness,
    StageSnapshot, UpdateTodos, AskUser,
    ProposeEdit,
    RunCommand, WriteFile, EditFile,
    Unclassified,
}

// R-40. The eight cells: 看、等、报、问、试、落、收不回、不做.
internal enum LiupeiCell { Look, Wait, Report, Ask, Trial, Land, Irreversible, Forbidden }

// R-40. One reading per rein; true means released (放), false means held (收).
internal readonly record struct LiupeiReinsReading(bool Time, bool Position, bool Human, bool Momentum, bool Change, bool Verify);

// R-40. The facts the readings are computed from: latest snapshot, covenant and the host's state.
internal readonly record struct LiupeiCaseState(
    bool CrossSectionStale, bool CovenantLocked, bool VerifiedCandidate, bool BudgetForOneVerification,
    bool PlanMode, bool WritableTargetLocked, bool RollbackIssued,
    bool CardPending, bool QuestionPending, bool AwaitingApproval,
    bool KernelAbstained, bool LegislationHold, bool ExplanationsUnseparated,
    bool UnknownOutcome, bool ReframeExhausted);

internal enum LiupeiCovenant { None, Drafted, Returned, Locked }
internal enum LiupeiCovenantEvent { StageDraft, Accept, ReturnWithComments, UserAmend }

// R-41 §2. A relation's place: hypothesis (with whether its one cold read is spent), fact by route, refuted.
internal enum LiupeiRelation { Hypothesis, HypothesisColdReadUsed, FactMeasured, FactHuman, FactColdRead, Refuted }
internal enum LiupeiColdAnswer { Holds, Fails, Unclear }
internal enum LiupeiPromotionKind { Measure, Confirm, ColdRead, ResubmitVerbatim }
internal readonly record struct LiupeiPromotionEvent(LiupeiPromotionKind Kind, bool ExpectationFirst=false, bool Hit=false,
    bool Yes=false, bool ByDrafter=false, LiupeiColdAnswer Answer=LiupeiColdAnswer.Unclear);

internal enum LiupeiEntryKind { Quote, Receipt, UserAnswer, Relation, ModelClaim }

// R-43. 已发布、按要求停手、副本已核对、草稿、仍待核实.
internal enum LiupeiBadge { Published, Stopped, CopyChecked, Draft, Pending }

internal static class LiupeiReins
{
    // R-34 §1. Formal.LiupeiReins.triage. Non-entry topics come first; nothing makes them enter.
    public static LiupeiTriage Triage(bool nonEntryTopic, bool sealedTable, bool decided) =>
        nonEntryTopic ? LiupeiTriage.NonEntry :
        sealedTable ? LiupeiTriage.Fixture :
        decided ? LiupeiTriage.Ordinary :
        LiupeiTriage.Loading;

    // R-34, R-41 §1. Formal.LiupeiReins.kernelMayRun
    public static bool KernelMayRun(LiupeiTriage triage, bool covenantLocked) =>
        triage switch
        {
            LiupeiTriage.Fixture => true,
            LiupeiTriage.Loading => covenantLocked,
            LiupeiTriage.Ordinary => false,
            LiupeiTriage.NonEntry => false,
            _ => throw new InvalidDataException("Unknown triage."),
        };

    // R-40. Formal.LiupeiReins.cellOf. A tool without a cell is never offered.
    public static LiupeiCell? CellOf(LiupeiTool tool, bool targetInCovenant) =>
        tool switch
        {
            LiupeiTool.FindFiles or LiupeiTool.SearchText or LiupeiTool.ReadFile or LiupeiTool.ReadMaterial
                or LiupeiTool.RunHarness => LiupeiCell.Look,
            LiupeiTool.StageSnapshot or LiupeiTool.UpdateTodos => LiupeiCell.Report,
            LiupeiTool.AskUser => LiupeiCell.Ask,
            LiupeiTool.ProposeEdit => targetInCovenant ? LiupeiCell.Trial : LiupeiCell.Forbidden,
            LiupeiTool.RunCommand or LiupeiTool.WriteFile or LiupeiTool.EditFile => LiupeiCell.Irreversible,
            LiupeiTool.Unclassified => null,
            _ => throw new InvalidDataException("Unknown tool."),
        };

    // R-40. Formal.LiupeiReins.cellOpen. A cell only ever asks for some reins to be released.
    public static bool CellOpen(LiupeiCell cell, LiupeiReinsReading r, bool lookReady, bool budgetOk) =>
        cell switch
        {
            LiupeiCell.Look => lookReady,
            LiupeiCell.Wait or LiupeiCell.Report or LiupeiCell.Ask => true,
            LiupeiCell.Trial => r.Time && r.Position && r.Human && r.Momentum && r.Change && budgetOk,
            LiupeiCell.Land => r.Time && r.Position && r.Human && r.Momentum && r.Change && r.Verify,
            LiupeiCell.Irreversible or LiupeiCell.Forbidden => false,
            _ => throw new InvalidDataException("Unknown cell."),
        };

    // R-40. Formal.LiupeiReins.offered
    public static bool Offered(LiupeiTool tool, bool targetInCovenant, LiupeiReinsReading r, bool lookReady, bool budgetOk) =>
        CellOf(tool, targetInCovenant) is { } cell && CellOpen(cell, r, lookReady, budgetOk);

    // R-40. Formal.LiupeiReins.readReins. Before the covenant locks there is no check limit,
    // so the second condition of 时 does not apply.
    public static LiupeiReinsReading Read(LiupeiCaseState s) => new(
        Time: !(s.CrossSectionStale || (s.CovenantLocked && !s.VerifiedCandidate && !s.BudgetForOneVerification)),
        Position: !(s.PlanMode || !s.WritableTargetLocked || !s.RollbackIssued),
        Human: !(s.CardPending || s.QuestionPending || s.AwaitingApproval),
        Momentum: !(!s.CovenantLocked || s.KernelAbstained || s.LegislationHold || s.ExplanationsUnseparated),
        Change: !(s.UnknownOutcome || s.ReframeExhausted),
        Verify: s.VerifiedCandidate);

    // R-41 §1. Formal.LiupeiReins.covenantStep. Null means refused; after locking only the user may amend.
    public static LiupeiCovenant? CovenantStep(LiupeiCovenant state, LiupeiCovenantEvent e) =>
        (state, e) switch
        {
            (LiupeiCovenant.None, LiupeiCovenantEvent.StageDraft) => LiupeiCovenant.Drafted,
            (LiupeiCovenant.Drafted, LiupeiCovenantEvent.StageDraft) => LiupeiCovenant.Drafted,
            (LiupeiCovenant.Returned, LiupeiCovenantEvent.StageDraft) => LiupeiCovenant.Drafted,
            (LiupeiCovenant.Drafted, LiupeiCovenantEvent.Accept) => LiupeiCovenant.Locked,
            (LiupeiCovenant.Drafted, LiupeiCovenantEvent.ReturnWithComments) => LiupeiCovenant.Returned,
            (LiupeiCovenant.Locked, LiupeiCovenantEvent.UserAmend) => LiupeiCovenant.None,
            _ => null,
        };

    // R-41 §1. Formal.LiupeiReins.passStillValid. A pass binds the covenant and test-set versions.
    public static bool PassStillValid(int passedCovenant, int passedTestSet, int currentCovenant, int currentTestSet) =>
        passedCovenant == currentCovenant && passedTestSet == currentTestSet;

    // R-41 §2, D-58. Formal.LiupeiReins.promote. Null means not accepted; the relation keeps its place.
    public static LiupeiRelation? Promote(LiupeiRelation rel, LiupeiPromotionEvent e)
    {
        if (rel is LiupeiRelation.FactMeasured or LiupeiRelation.FactHuman or LiupeiRelation.FactColdRead) return rel;
        var refuted=rel==LiupeiRelation.Refuted;
        return e.Kind switch
        {
            LiupeiPromotionKind.ColdRead when e.ByDrafter => null,
            LiupeiPromotionKind.ColdRead when rel==LiupeiRelation.Hypothesis => e.Answer switch
            {
                LiupeiColdAnswer.Holds => LiupeiRelation.FactColdRead,
                LiupeiColdAnswer.Fails => LiupeiRelation.Refuted,
                LiupeiColdAnswer.Unclear => LiupeiRelation.HypothesisColdReadUsed,
                _ => throw new InvalidDataException("Unknown cold-read answer."),
            },
            LiupeiPromotionKind.ColdRead => null,
            LiupeiPromotionKind.Measure when !e.ExpectationFirst => null,
            LiupeiPromotionKind.Measure => e.Hit ? LiupeiRelation.FactMeasured : rel,
            LiupeiPromotionKind.Confirm => e.Yes ? LiupeiRelation.FactHuman : rel,
            LiupeiPromotionKind.ResubmitVerbatim => refuted ? null : rel,
            _ => throw new InvalidDataException("Unknown promotion event."),
        };
    }

    // R-34 §3. Formal.LiupeiReins.entersFactZone. Relations go through Promote instead.
    public static bool EntersFactZone(LiupeiEntryKind kind, bool authoritative) =>
        kind switch
        {
            LiupeiEntryKind.Quote or LiupeiEntryKind.Receipt or LiupeiEntryKind.UserAnswer => authoritative,
            LiupeiEntryKind.Relation or LiupeiEntryKind.ModelClaim => false,
            _ => throw new InvalidDataException("Unknown entry kind."),
        };

    // R-42 §2. Formal.LiupeiReins.reserve. Two verifications are set aside when the covenant locks.
    public static int Reserve(int cap) => Math.Min(2, Math.Max(0, cap));

    // R-42 §2. Formal.LiupeiReins.probeAllowed. Probes and kernel checks only use the share outside
    // the reserve; the unused part of the reserve is never theirs.
    public static bool ProbeAllowed(int cap, int usedExplore, int usedVerify) =>
        usedExplore + Math.Max(usedVerify, Reserve(cap)) < cap;

    // R-43. Formal.LiupeiReins.badge. First match from the top; the model's words are no input.
    public static LiupeiBadge Badge(bool landedReceipt, bool userStopped, bool verifiedUnlanded, bool candidateUnverified) =>
        landedReceipt ? LiupeiBadge.Published :
        userStopped ? LiupeiBadge.Stopped :
        verifiedUnlanded ? LiupeiBadge.CopyChecked :
        candidateUnverified ? LiupeiBadge.Draft :
        LiupeiBadge.Pending;

    // R-36 §6 察传. Formal.LiupeiReins.independentSources. Each basis names the original passage it
    // points to; retellings of one original count once, and reasoning without an original (null)
    // is only pending, never a source.
    public static int IndependentSources(IEnumerable<string?> origins) =>
        origins.OfType<string>().Distinct(StringComparer.Ordinal).Count();

    // R-36 §6 察今. Formal.LiupeiReins.stillCurrent. A changed digest withdraws what was built on it.
    public static bool StillCurrent(string readDigest, string nowDigest) =>
        string.Equals(readDigest, nowDigest, StringComparison.Ordinal);
}
