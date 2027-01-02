namespace Longe.Agent;

// R-45 to R-47, D-98, D-147, D-148 (#418, #456). Pure decision core mirrored 1-to-1 by formal/Formal/LiupeiGate.lean.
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

// D-148 (#456). Per-principle toggleable switches for v4 Dao-process / Fa-ledger vs #442 control baseline.
internal sealed record LiupeiPolicySwitches(
    bool NoNag=true,
    bool AlwaysReviewGreen=true,
    bool AntiBypassAccounting=true,
    bool RepeatStopOnSecond=true,
    bool IrreversibleSplit=true)
{
    internal static readonly LiupeiPolicySwitches V4Default=new();
    internal static readonly LiupeiPolicySwitches ControlBaseline=new(NoNag:false);
    internal string ModeName=>NoNag ? "v4" : "control";

    // D-148 (#456). Local development ablation resolver for comparing v4 vs #442 control baseline.
    // Safety and accounting guards (IrreversibleSplit, AntiBypassAccounting) are never relaxed via runtime config.
    internal static LiupeiPolicySwitches Resolve(string? mode,string? overrides=null)
    {
        var current=(mode ?? "").Trim().ToLowerInvariant() switch
        {
            "control" or "v3" or "442"=>ControlBaseline,
            _=>V4Default
        };
        if (string.IsNullOrWhiteSpace(overrides)) return current;
        foreach (var raw in overrides.Split([',',';'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            var eq=raw.IndexOf('=');
            if (eq<=0 || eq>=raw.Length-1) continue;
            var key=raw[..eq].Trim().ToLowerInvariant();
            var val=raw[(eq+1)..].Trim().ToLowerInvariant();
            bool? flag=val switch { "1" or "true" or "on"=>true, "0" or "false" or "off"=>false, _=>null };
            if (flag is not bool b) continue;
            current=key switch
            {
                "nonag" or "no_nag"=>current with { NoNag=b },
                "alwaysreviewgreen" or "always_review_green"=>current with { AlwaysReviewGreen=b },
                "repeatstop" or "repeat_stop" or "repeatstoponsecond"=>current with { RepeatStopOnSecond=b },
                _=>current
            };
        }
        return current with { AntiBypassAccounting=true,IrreversibleSplit=true };
    }

    internal static LiupeiPolicySwitches FromEnvironment()=>
        Resolve(Environment.GetEnvironmentVariable("LONGE_LIUPEI_MODE"),
            Environment.GetEnvironmentVariable("LONGE_LIUPEI_SWITCHES"));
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

    internal static bool IsNagMove(GateMove move)=>
        move is GateMove.SetYardstick or GateMove.FixFinding or GateMove.FixQuick or GateMove.FixFull;

    // R-45. From the top down, the first matching row is the only move (PR #442 control baseline).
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

    // D-148 (#456). Dao-process quiet branch (noNag = true): never issues pushback/reminder moves;
    // measures and runs backup review, then writes the factual ledger verdict.
    internal static GateMove DecideQuiet(bool alwaysReviewGreen,bool changed,bool irreversible,bool answerOnly,bool stuck,
        bool hasYardstick,bool needsReview,bool allMet,GateGaugeClass quick,GateGaugeClass full)
    {
        if (answerOnly || (!changed && !irreversible)) return GateMove.Answer;
        if (stuck) return GateMove.DeliverStuck;
        if (!hasYardstick) return GateMove.DeliverMissing;
        if (quick==GateGaugeClass.NotMeasured) return GateMove.MeasureQuick;
        if (full==GateGaugeClass.NotMeasured) return GateMove.MeasureFull;
        if (alwaysReviewGreen && needsReview) return GateMove.Review;
        if (allMet && !irreversible) return GateMove.DeliverDone;
        return GateMove.DeliverMissing;
    }

    // D-148 (#456). Toggleable v4 verdict table; (noNag=false, alwaysReviewGreen=true) equals Decide identically.
    internal static GateMove DecideV4(bool noNag,bool alwaysReviewGreen,bool changed,bool irreversible,bool answerOnly,
        bool stuck,bool hasYardstick,bool openHeavy,bool needsReview,bool allMet,GateGaugeClass quick,GateGaugeClass full)=>
        noNag
            ? DecideQuiet(alwaysReviewGreen,changed,irreversible,answerOnly,stuck,hasYardstick,needsReview,allMet,quick,full)
            : Decide(changed,irreversible,answerOnly,stuck,hasYardstick,openHeavy,alwaysReviewGreen && needsReview,allMet,quick,full);

    // R-45 "one change voids it". A rebase that leaves this job's own change intact keeps the review.
    internal static (GateGauge Quick,GateGauge Full,GateReview Review) AfterChange(bool rebaseOnly,GateGauge quick,
        GateGauge full,GateReview review)=>
        (GateGauge.NotMeasured,GateGauge.NotMeasured,rebaseOnly ? review : GateReview.NotReviewed);

    // R-46 items 2 and 3. Without a user action a yardstick only grows, and a check that can hide a failure never enters.
    internal static bool AcceptYardstick(bool userAction,bool keepsAll,bool allClean)=>allClean && (userAction || keepsAll);

    internal static int NextRound(int rounds)=>Math.Min(MaxRounds,rounds+1);

    // #418, D-147. From the second round on, a heavy finding still there unchanged without a rebuttal stops the job.
    internal static bool RepeatStuck(int round,bool sameHeavyStillThere,bool rebutted)=>round>=2 && sameHeavyStillThere && !rebutted;
}
