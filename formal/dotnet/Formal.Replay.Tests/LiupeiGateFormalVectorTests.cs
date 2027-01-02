using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Workbench R-45 to R-47, D-98 (#418). Exhaustive replay of the 六辔 Agent step-1 verdict table.</summary>
public sealed class LiupeiGateFormalVectorTests
{
    private const string FileName = "liupei-gate-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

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

    private static string Name(GateMove move) => move switch
    {
        GateMove.Answer => "answer",
        GateMove.DeliverStuck => "deliver_stuck",
        GateMove.SetYardstick => "set_yardstick",
        GateMove.FixFinding => "fix_finding",
        GateMove.MeasureQuick => "measure_quick",
        GateMove.FixQuick => "fix_quick",
        GateMove.Review => "review",
        GateMove.MeasureFull => "measure_full",
        GateMove.FixFull => "fix_full",
        GateMove.DeliverDone => "deliver_done",
        GateMove.DeliverMissing => "deliver_missing",
        _ => throw new InvalidOperationException(move.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "decide":
                Assert.Equal(v.GetString("expected"), Name(LiupeiGateDecisions.Decide(
                    v.GetBoolean("changed"), v.GetBoolean("irreversible"), v.GetBoolean("answerOnly"),
                    v.GetBoolean("stuck"), v.GetBoolean("hasYardstick"), v.GetBoolean("openHeavy"),
                    v.GetBoolean("needsReview"), v.GetBoolean("allMet"),
                    Class(v.GetString("quick")), Class(v.GetString("full")))));
                Assert.Equal(v.GetString("expected"), Name(LiupeiGateDecisions.DecideV4(
                    noNag: false, alwaysReviewGreen: true,
                    v.GetBoolean("changed"), v.GetBoolean("irreversible"), v.GetBoolean("answerOnly"),
                    v.GetBoolean("stuck"), v.GetBoolean("hasYardstick"), v.GetBoolean("openHeavy"),
                    v.GetBoolean("needsReview"), v.GetBoolean("allMet"),
                    Class(v.GetString("quick")), Class(v.GetString("full")))));
                break;
            case "decideQuiet":
            {
                var expected = v.GetString("expected");
                var ag = v.GetBoolean("alwaysReviewGreen");
                var q = Class(v.GetString("quick"));
                var f = Class(v.GetString("full"));
                Assert.Equal(expected, Name(LiupeiGateDecisions.DecideQuiet(
                    ag, v.GetBoolean("changed"), v.GetBoolean("irreversible"), v.GetBoolean("answerOnly"),
                    v.GetBoolean("stuck"), v.GetBoolean("hasYardstick"), v.GetBoolean("needsReview"),
                    v.GetBoolean("allMet"), q, f)));
                // Also verify DecideV4(noNag: true, ...) is independent of openHeavy and matches decideQuiet.
                foreach (var openHeavy in new[] { false, true })
                    Assert.Equal(expected, Name(LiupeiGateDecisions.DecideV4(
                        noNag: true, alwaysReviewGreen: ag,
                        v.GetBoolean("changed"), v.GetBoolean("irreversible"), v.GetBoolean("answerOnly"),
                        v.GetBoolean("stuck"), v.GetBoolean("hasYardstick"), openHeavy,
                        v.GetBoolean("needsReview"), v.GetBoolean("allMet"), q, f)));
                break;
            }
            case "allMet":
                Assert.Equal(v.GetBoolean("expected"), LiupeiGateDecisions.AllMet(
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
                var (quick, full, review) = LiupeiGateDecisions.AfterChange(v.GetBoolean("rebaseOnly"),
                    Gauge(v.GetString("quick")), Gauge(v.GetString("full")), Review(v.GetString("review")));
                Assert.Equal(v.GetString("expected"), $"{Name(quick)}/{Name(full)}/{Name(review)}");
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
