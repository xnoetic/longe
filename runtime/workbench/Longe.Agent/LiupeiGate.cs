namespace Longe.Agent;

// R-45 to R-47, D-98, #418. Pure decision core mirrored 1-to-1 by formal/Formal/LiupeiGate.lean.
// Step 1 leaves out cells 3 and 11: freshness is not checked and irreversible actions are never released.
internal enum GateGauge { NotMeasured, Pass, NewFail, NoResult }
internal enum GateReview { NotReviewed, Reviewed, Unavailable }
internal enum GateGaugeClass { NotMeasured, NewFail, Other }
internal enum GateMove
{
    Answer,
    DeliverStuck,
    SetYardstick,
    FixFinding,
    MeasureQuick,
    FixQuick,
    Review,
    MeasureFull,
    FixFull,
    DeliverDone,
    DeliverMissing
}

internal static class LiupeiGateDecisions
{
    internal const int MaxRounds=3;

    // R-45 "conditions all met". Step 1 does not check freshness.
    internal static bool AllMet(GateGauge quick,GateGauge full,GateReview review,bool openHeavy,bool disputed,bool mustLook)=>
        quick==GateGauge.Pass && full==GateGauge.Pass && review==GateReview.Reviewed && !openHeavy && !disputed && !mustLook;

    internal static GateGaugeClass Class(GateGauge gauge)=>gauge switch
    {
        GateGauge.NotMeasured=>GateGaugeClass.NotMeasured,
        GateGauge.NewFail=>GateGaugeClass.NewFail,
        _=>GateGaugeClass.Other
    };

    internal static bool NeedsReview(GateReview review,int rounds)=>review==GateReview.NotReviewed && rounds<MaxRounds;

    // R-45. From the top down, the first matching row is the only move.
    internal static GateMove Decide(bool changed,bool irreversible,bool answerOnly,bool stuck,bool hasYardstick,bool openHeavy,
        bool needsReview,bool allMet,GateGaugeClass quick,GateGaugeClass full)
    {
        if (answerOnly || (!changed && !irreversible)) return GateMove.Answer;
        if (stuck) return GateMove.DeliverStuck;
        if (!hasYardstick) return GateMove.SetYardstick;
        if (openHeavy) return GateMove.FixFinding;
        if (quick==GateGaugeClass.NotMeasured) return GateMove.MeasureQuick;
        if (quick==GateGaugeClass.NewFail) return GateMove.FixQuick;
        if (needsReview) return GateMove.Review;
        if (full==GateGaugeClass.NotMeasured) return GateMove.MeasureFull;
        if (full==GateGaugeClass.NewFail) return GateMove.FixFull;
        if (allMet && !irreversible) return GateMove.DeliverDone;
        return GateMove.DeliverMissing;
    }

    // R-45 "one change voids it". A rebase that leaves this job's own change intact keeps the review.
    internal static (GateGauge Quick,GateGauge Full,GateReview Review) AfterChange(bool rebaseOnly,GateGauge quick,
        GateGauge full,GateReview review)=>
        (GateGauge.NotMeasured,GateGauge.NotMeasured,rebaseOnly ? review : GateReview.NotReviewed);

    // R-46 items 2 and 3. Without a user action a yardstick only grows, and a check that can hide a failure never enters.
    internal static bool AcceptYardstick(bool userAction,bool keepsAll,bool allClean)=>allClean && (userAction || keepsAll);

    internal static int NextRound(int rounds)=>Math.Min(MaxRounds,rounds+1);

    // #418. From the second round on, a heavy finding still there unchanged without a rebuttal stops the job.
    internal static bool RepeatStuck(int round,bool sameHeavyStillThere,bool rebutted)=>round>=2 && sameHeavyStillThere && !rebutted;
}
