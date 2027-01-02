namespace Longe.Agent;

// D-58, D-94, D-98 (step 3 cleanup). Retained shared decisions still used by enterprise Worker
// (WorkerLiupei / WorkerLiupeiAnalysis) and attached-table triage:
// seven-topic non-entry triage and relation promotion gate.
// Matches formal/Formal/LiupeiReins.lean 1-to-1 and is exhaustively replayed by
// Formal.Replay.Tests.LiupeiReinsFormalVectorTests.
internal enum LiupeiTriage { NonEntry, Fixture, Plain }

// R-13 (Worker), D-58. A relation's place: hypothesis (with whether its one cold read is spent), fact by route, refuted.
internal enum LiupeiRelation { Hypothesis, HypothesisColdReadUsed, FactMeasured, FactHuman, FactColdRead, Refuted }
internal enum LiupeiColdAnswer { Holds, Fails, Unclear }
internal enum LiupeiPromotionKind { Measure, Confirm, ColdRead, ResubmitVerbatim }
internal readonly record struct LiupeiPromotionEvent(LiupeiPromotionKind Kind, bool ExpectationFirst=false, bool Hit=false,
    bool Yes=false, bool ByDrafter=false, LiupeiColdAnswer Answer=LiupeiColdAnswer.Unclear);

internal static class LiupeiReins
{
    // Formal.LiupeiReins.triage. Non-entry topics come first; no table makes them enter.
    public static LiupeiTriage Triage(bool nonEntryTopic, bool hasTable) =>
        nonEntryTopic ? LiupeiTriage.NonEntry :
        hasTable ? LiupeiTriage.Fixture :
        LiupeiTriage.Plain;

    // Formal.LiupeiReins.kernelMayRun
    public static bool KernelMayRun(LiupeiTriage triage) =>
        triage switch
        {
            LiupeiTriage.Fixture => true,
            LiupeiTriage.NonEntry => false,
            LiupeiTriage.Plain => false,
            _ => throw new InvalidDataException("Unknown triage."),
        };

    // D-58, D-94. Formal.LiupeiReins.promote. Null means not accepted; the relation keeps its place.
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
}
