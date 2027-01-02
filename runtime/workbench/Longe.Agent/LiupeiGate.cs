namespace Longe.Agent;

// R-45 to R-48, D-98, D-147, D-148 (#418, #456). Pure decision core mirrored 1-to-1 by formal/Formal/LiupeiGate.lean.
// Full 13-cell verdict table including cell 3 (freshness) and cell 11 (irreversible action release & verification).
internal enum GateFreshness { Fresh, Stale, Unavailable }
internal enum GateGauge { NotMeasured, Pass, NewFail, NoResult }
internal enum GateReview { NotReviewed, Reviewed, Unavailable }
internal enum GateGaugeClass { NotMeasured, NewFail, Other }
internal enum GateOutAction { None, Pending, RanUnverified, Verified }
internal enum GateOutClass { None, PendingBlocked, PendingReady, PendingOverride, RanUnverified, Verified }
internal enum GateWorkOut { None, PendingBlocked, PendingReady }
internal enum GateMove
{
    Answer,
    DeliverStuck,
    Reread,
    SetYardstick,
    FixFinding,
    MeasureQuick,
    FixQuick,
    Review,
    MeasureFull,
    FixFull,
    RunIrreversible,
    VerifyIrreversible,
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

    // R-45 "conditions all met": fresh basis, quick+full pass, reviewed, no open heavy, no disputed, no unlooked manual.
    internal static bool AllMet(GateFreshness freshness,GateGauge quick,GateGauge full,GateReview review,
        bool openHeavy,bool disputed,bool mustLook)=>
        freshness==GateFreshness.Fresh && quick==GateGauge.Pass && full==GateGauge.Pass &&
        review==GateReview.Reviewed && !openHeavy && !disputed && !mustLook;

    internal static GateGaugeClass Class(GateGauge gauge)=>gauge switch
    {
        GateGauge.NotMeasured=>GateGaugeClass.NotMeasured,
        GateGauge.NewFail=>GateGaugeClass.NewFail,
        _=>GateGaugeClass.Other
    };

    internal static GateOutClass ClassifyOut(GateOutAction outAction,bool allMet,bool authorized,bool overrideOnce)=>
        outAction switch
        {
            GateOutAction.None=>GateOutClass.None,
            GateOutAction.Verified=>GateOutClass.Verified,
            GateOutAction.RanUnverified=>GateOutClass.RanUnverified,
            GateOutAction.Pending=>overrideOnce ? GateOutClass.PendingOverride
                : allMet && authorized ? GateOutClass.PendingReady
                : GateOutClass.PendingBlocked,
            _=>GateOutClass.None
        };

    internal static GateWorkOut ToWorkOut(GateOutClass outClass)=>outClass switch
    {
        GateOutClass.None=>GateWorkOut.None,
        GateOutClass.PendingReady=>GateWorkOut.PendingReady,
        _=>GateWorkOut.PendingBlocked
    };

    internal static bool NeedsReview(GateReview review,int rounds)=>review==GateReview.NotReviewed && rounds<MaxRounds;

    internal static bool IsNagMove(GateMove move)=>
        move is GateMove.Reread or GateMove.SetYardstick or GateMove.FixFinding or GateMove.FixQuick or GateMove.FixFull;

    internal static GateMove? DecideTop(bool changed,bool answerOnly,bool stuck,GateOutClass outClass,bool allMet)
    {
        if (answerOnly || (!changed && outClass==GateOutClass.None)) return GateMove.Answer;
        if (stuck) return GateMove.DeliverStuck;
        if (outClass==GateOutClass.RanUnverified) return GateMove.VerifyIrreversible;
        if (outClass==GateOutClass.PendingOverride) return GateMove.RunIrreversible;
        if (outClass==GateOutClass.Verified) return allMet ? GateMove.DeliverDone : GateMove.DeliverMissing;
        return null;
    }

    internal static GateMove DecideWork(bool stale,bool hasYardstick,bool openHeavy,bool needsReview,bool allMet,
        GateWorkOut outWork,GateGaugeClass quick,GateGaugeClass full)
    {
        if (stale) return GateMove.Reread;
        if (!hasYardstick) return GateMove.SetYardstick;
        if (openHeavy) return GateMove.FixFinding;
        if (quick==GateGaugeClass.NotMeasured) return GateMove.MeasureQuick;
        if (quick==GateGaugeClass.NewFail) return GateMove.FixQuick;
        if (needsReview) return GateMove.Review;
        if (full==GateGaugeClass.NotMeasured) return GateMove.MeasureFull;
        if (full==GateGaugeClass.NewFail) return GateMove.FixFull;
        if (outWork==GateWorkOut.PendingReady) return GateMove.RunIrreversible;
        if (allMet && outWork==GateWorkOut.None) return GateMove.DeliverDone;
        return GateMove.DeliverMissing;
    }

    internal static GateMove DecideQuietWork(bool alwaysReviewGreen,bool hasYardstick,bool needsReview,bool allMet,
        GateWorkOut outWork,GateGaugeClass quick,GateGaugeClass full)
    {
        if (!hasYardstick) return GateMove.DeliverMissing;
        if (quick==GateGaugeClass.NotMeasured) return GateMove.MeasureQuick;
        if (full==GateGaugeClass.NotMeasured) return GateMove.MeasureFull;
        if (alwaysReviewGreen && needsReview) return GateMove.Review;
        if (outWork==GateWorkOut.PendingReady) return GateMove.RunIrreversible;
        if (allMet && outWork==GateWorkOut.None) return GateMove.DeliverDone;
        return GateMove.DeliverMissing;
    }

    // R-45. Full 13-cell verdict table (PR #442 control baseline extended with cells 3 and 11).
    internal static GateMove Decide(bool changed,bool answerOnly,bool stuck,bool stale,bool hasYardstick,bool openHeavy,
        bool needsReview,bool allMet,GateOutClass outClass,GateGaugeClass quick,GateGaugeClass full)=>
        DecideTop(changed,answerOnly,stuck,outClass,allMet)
        ?? DecideWork(stale,hasYardstick,openHeavy,needsReview,allMet,ToWorkOut(outClass),quick,full);

    // D-148 (#456). Dao-process quiet branch (noNag = true): never issues pushback/reminder moves;
    // measures, runs backup review, executes authorized/overridden cell 11, then writes the factual ledger verdict.
    internal static GateMove DecideQuiet(bool alwaysReviewGreen,bool changed,bool answerOnly,bool stuck,
        bool hasYardstick,bool needsReview,bool allMet,GateOutClass outClass,GateGaugeClass quick,GateGaugeClass full)=>
        DecideTop(changed,answerOnly,stuck,outClass,allMet)
        ?? DecideQuietWork(alwaysReviewGreen,hasYardstick,needsReview,allMet,ToWorkOut(outClass),quick,full);

    // D-148 (#456). Toggleable v4 verdict table; (noNag=false, alwaysReviewGreen=true) equals Decide identically.
    internal static GateMove DecideV4(bool noNag,bool alwaysReviewGreen,bool changed,bool answerOnly,bool stuck,bool stale,
        bool hasYardstick,bool openHeavy,bool needsReview,bool allMet,GateOutClass outClass,
        GateGaugeClass quick,GateGaugeClass full)=>
        noNag
            ? DecideQuiet(alwaysReviewGreen,changed,answerOnly,stuck,hasYardstick,needsReview,allMet,outClass,quick,full)
            : Decide(changed,answerOnly,stuck,stale,hasYardstick,openHeavy,alwaysReviewGreen && needsReview,allMet,outClass,quick,full);

    // R-45 "one change voids it" + R-48 items 5 & 7.
    // Local changes caused by the irreversible action itself preserve prior gauges and review, consuming only overrideOnce.
    // Any other change resets gauges (and review unless rebaseOnly) and voids any prior overrideOnce release.
    internal static (GateGauge Quick,GateGauge Full,GateReview Review,bool OverrideOnce) AfterChange(
        bool rebaseOnly,bool fromIrreversible,GateGauge quick,GateGauge full,GateReview review,bool overrideOnce)=>
        fromIrreversible
            ? (quick,full,review,false)
            : (GateGauge.NotMeasured,GateGauge.NotMeasured,rebaseOnly ? review : GateReview.NotReviewed,false);

    // R-46 items 2 and 3. Without a user action a yardstick only grows, and a check that can hide a failure never enters.
    internal static bool AcceptYardstick(bool userAction,bool keepsAll,bool allClean)=>allClean && (userAction || keepsAll);

    internal static int NextRound(int rounds)=>Math.Min(MaxRounds,rounds+1);

    // #418, D-147. From the second round on, a heavy finding still there unchanged without a rebuttal stops the job.
    internal static bool RepeatStuck(int round,bool sameHeavyStillThere,bool rebutted)=>round>=2 && sameHeavyStillThere && !rebutted;
}
