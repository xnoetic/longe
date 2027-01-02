using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Workbench R-45 to R-48, D-98, D-147, D-148 (#418, #456). Exhaustive replay of the full 13-cell 六辔 Agent verdict table.</summary>
public sealed class LiupeiGateFormalVectorTests
{
    private const string FileName = "liupei-gate-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static GateFreshness Freshness(string text) => text switch
    {
        "fresh" => GateFreshness.Fresh,
        "stale" => GateFreshness.Stale,
        "unavailable" => GateFreshness.Unavailable,
        _ => throw new InvalidOperationException(text)
    };

    private static GateGauge Gauge(string text) => text switch
    {
        "not_measured" => GateGauge.NotMeasured,
        "pass" => GateGauge.Pass,
        "new_fail" => GateGauge.NewFail,
        "no_result" => GateGauge.NoResult,
        _ => throw new InvalidOperationException(text)
    };

    private static string Name(GateGauge gauge) => gauge switch
    {
        GateGauge.NotMeasured => "not_measured",
        GateGauge.Pass => "pass",
        GateGauge.NewFail => "new_fail",
        _ => "no_result"
    };

    private static GateReview Review(string text) => text switch
    {
        "not_reviewed" => GateReview.NotReviewed,
        "reviewed" => GateReview.Reviewed,
        "unavailable" => GateReview.Unavailable,
        _ => throw new InvalidOperationException(text)
    };

    private static string Name(GateReview review) => review switch
    {
        GateReview.NotReviewed => "not_reviewed",
        GateReview.Reviewed => "reviewed",
        _ => "unavailable"
    };

    private static GateGaugeClass Class(string text) => text switch
    {
        "not_measured" => GateGaugeClass.NotMeasured,
        "new_fail" => GateGaugeClass.NewFail,
        "other" => GateGaugeClass.Other,
        _ => throw new InvalidOperationException(text)
    };

    private static string Name(GateGaugeClass value) => value switch
    {
        GateGaugeClass.NotMeasured => "not_measured",
        GateGaugeClass.NewFail => "new_fail",
        _ => "other"
    };

    private static GateOutAction OutAction(string text) => text switch
    {
        "none" => GateOutAction.None,
        "pending" => GateOutAction.Pending,
        "ran_unverified" => GateOutAction.RanUnverified,
        "verified" => GateOutAction.Verified,
        _ => throw new InvalidOperationException(text)
    };

    private static GateOutClass OutClass(string text) => text switch
    {
        "none" => GateOutClass.None,
        "pending_blocked" => GateOutClass.PendingBlocked,
        "pending_ready" => GateOutClass.PendingReady,
        "pending_override" => GateOutClass.PendingOverride,
        "ran_unverified" => GateOutClass.RanUnverified,
        "verified" => GateOutClass.Verified,
        _ => throw new InvalidOperationException(text)
    };

    private static string Name(GateOutClass value) => value switch
    {
        GateOutClass.None => "none",
        GateOutClass.PendingBlocked => "pending_blocked",
        GateOutClass.PendingReady => "pending_ready",
        GateOutClass.PendingOverride => "pending_override",
        GateOutClass.RanUnverified => "ran_unverified",
        _ => "verified"
    };

    private static GateWorkOut WorkOut(string text) => text switch
    {
        "none" => GateWorkOut.None,
        "pending_blocked" => GateWorkOut.PendingBlocked,
        "pending_ready" => GateWorkOut.PendingReady,
        _ => throw new InvalidOperationException(text)
    };

    private static GateOutClass FromWorkOut(GateWorkOut w) => w switch
    {
        GateWorkOut.None => GateOutClass.None,
        GateWorkOut.PendingReady => GateOutClass.PendingReady,
        _ => GateOutClass.PendingBlocked
    };

    private static string Name(GateMove move) => move switch
    {
        GateMove.Answer => "answer",
        GateMove.DeliverStuck => "deliver_stuck",
        GateMove.Reread => "reread",
        GateMove.SetYardstick => "set_yardstick",
        GateMove.FixFinding => "fix_finding",
        GateMove.MeasureQuick => "measure_quick",
        GateMove.FixQuick => "fix_quick",
        GateMove.Review => "review",
        GateMove.MeasureFull => "measure_full",
        GateMove.FixFull => "fix_full",
        GateMove.RunIrreversible => "run_irreversible",
        GateMove.VerifyIrreversible => "verify_irreversible",
        GateMove.DeliverDone => "deliver_done",
        GateMove.DeliverMissing => "deliver_missing",
        _ => throw new InvalidOperationException(move.ToString())
    };

    private static string OptName(GateMove? move) => move is { } m ? Name(m) : "none";

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "outClass":
                Assert.Equal(v.GetString("expected"), Name(LiupeiGateDecisions.ClassifyOut(
                    OutAction(v.GetString("out")), v.GetBoolean("allMet"),
                    v.GetBoolean("authorized"), v.GetBoolean("overrideOnce"))));
                break;
            case "decideTop":
                Assert.Equal(v.GetString("expected"), OptName(LiupeiGateDecisions.DecideTop(
                    v.GetBoolean("changed"), v.GetBoolean("answerOnly"), v.GetBoolean("stuck"),
                    OutClass(v.GetString("out")), v.GetBoolean("allMet"))));
                break;
            case "decideWork":
            {
                var expected = v.GetString("expected");
                var outW = WorkOut(v.GetString("out"));
                var outC = FromWorkOut(outW);
                var q = Class(v.GetString("quick"));
                var f = Class(v.GetString("full"));
                Assert.Equal(expected, Name(LiupeiGateDecisions.DecideWork(
                    v.GetBoolean("stale"), v.GetBoolean("hasYardstick"), v.GetBoolean("openHeavy"),
                    v.GetBoolean("needsReview"), v.GetBoolean("allMet"), outW, q, f)));
                Assert.Equal(expected, Name(LiupeiGateDecisions.Decide(
                    changed: true, answerOnly: false, stuck: false,
                    v.GetBoolean("stale"), v.GetBoolean("hasYardstick"), v.GetBoolean("openHeavy"),
                    v.GetBoolean("needsReview"), v.GetBoolean("allMet"), outC, q, f)));
                Assert.Equal(expected, Name(LiupeiGateDecisions.DecideV4(
                    noNag: false, alwaysReviewGreen: true,
                    changed: true, answerOnly: false, stuck: false,
                    v.GetBoolean("stale"), v.GetBoolean("hasYardstick"), v.GetBoolean("openHeavy"),
                    v.GetBoolean("needsReview"), v.GetBoolean("allMet"), outC, q, f)));
                break;
            }
            case "decideQuietWork":
            {
                var expected = v.GetString("expected");
                var ag = v.GetBoolean("alwaysReviewGreen");
                var outW = WorkOut(v.GetString("out"));
                var outC = FromWorkOut(outW);
                var q = Class(v.GetString("quick"));
                var f = Class(v.GetString("full"));
                Assert.Equal(expected, Name(LiupeiGateDecisions.DecideQuietWork(
                    ag, v.GetBoolean("hasYardstick"), v.GetBoolean("needsReview"),
                    v.GetBoolean("allMet"), outW, q, f)));
                Assert.Equal(expected, Name(LiupeiGateDecisions.DecideQuiet(
                    ag, changed: true, answerOnly: false, stuck: false,
                    v.GetBoolean("hasYardstick"), v.GetBoolean("needsReview"),
                    v.GetBoolean("allMet"), outC, q, f)));
                foreach (var stale in new[] { false, true })
                    foreach (var openHeavy in new[] { false, true })
                        Assert.Equal(expected, Name(LiupeiGateDecisions.DecideV4(
                            noNag: true, alwaysReviewGreen: ag,
                            changed: true, answerOnly: false, stuck: false, stale,
                            v.GetBoolean("hasYardstick"), openHeavy, v.GetBoolean("needsReview"),
                            v.GetBoolean("allMet"), outC, q, f)));
                break;
            }
            case "allMet":
                Assert.Equal(v.GetBoolean("expected"), LiupeiGateDecisions.AllMet(
                    Freshness(v.GetString("freshness")),
                    Gauge(v.GetString("quick")), Gauge(v.GetString("full")), Review(v.GetString("review")),
                    v.GetBoolean("openHeavy"), v.GetBoolean("disputed"), v.GetBoolean("mustLook")));
                break;
            case "gaugeClass":
                Assert.Equal(v.GetString("expected"), Name(LiupeiGateDecisions.Class(Gauge(v.GetString("gauge")))));
                break;
            case "needsReview":
                Assert.Equal(v.GetBoolean("expected"),
                    LiupeiGateDecisions.NeedsReview(Review(v.GetString("review")), v.GetInt32("rounds")));
                break;
            case "afterChange":
                var (quick, full, review, ov) = LiupeiGateDecisions.AfterChange(
                    v.GetBoolean("rebaseOnly"), v.GetBoolean("fromIrreversible"),
                    Gauge(v.GetString("quick")), Gauge(v.GetString("full")),
                    Review(v.GetString("review")), v.GetBoolean("overrideOnce"));
                Assert.Equal(v.GetString("expected"), $"{Name(quick)}/{Name(full)}/{Name(review)}/{(ov ? "true" : "false")}");
                break;
            case "acceptYardstick":
                Assert.Equal(v.GetBoolean("expected"), LiupeiGateDecisions.AcceptYardstick(
                    v.GetBoolean("userAction"), v.GetBoolean("keepsAll"), v.GetBoolean("allClean")));
                break;
            case "nextRound":
                Assert.Equal(v.GetInt32("expected"), LiupeiGateDecisions.NextRound(v.GetInt32("rounds")));
                break;
            case "repeatStuck":
                Assert.Equal(v.GetBoolean("expected"), LiupeiGateDecisions.RepeatStuck(
                    v.GetInt32("round"), v.GetBoolean("sameHeavyStillThere"), v.GetBoolean("rebutted")));
                break;
            default:
                throw new InvalidOperationException(op);
        }
    }
}
