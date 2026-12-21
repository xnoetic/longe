using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Workbench R-22, D-85, D-89 (#159, #176, #180). Exhaustive replay of Independent Cold Review decisions.</summary>
public sealed class ColdReviewFormalVectorTests
{
    private const string FileName = "cold-review-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static AccessMode ParseMode(string text) => text switch
    {
        "plan" => AccessMode.Plan,
        "ask" => AccessMode.Ask,
        "acceptEdits" => AccessMode.AcceptEdits,
        "full" => AccessMode.Full,
        _ => throw new InvalidOperationException(text)
    };

    private static string FormatOrigin(ColdReviewOriginKind origin) => origin switch
    {
        ColdReviewOriginKind.CrossVendorCrossFamily => "cross_vendor_cross_family",
        ColdReviewOriginKind.SameEndpointCrossFamily => "same_endpoint_cross_family",
        ColdReviewOriginKind.SameOrigin => "same_origin",
        _ => throw new InvalidOperationException(origin.ToString())
    };

    private static string FormatVerdict(ColdReviewAdmitVerdict verdict) => verdict switch
    {
        ColdReviewAdmitVerdict.Allow => "allow",
        ColdReviewAdmitVerdict.DenyGroup => "deny_group",
        ColdReviewAdmitVerdict.DenyBlocked => "deny_blocked",
        ColdReviewAdmitVerdict.DenyDegraded => "deny_degraded",
        ColdReviewAdmitVerdict.DenyOutbound => "deny_outbound",
        ColdReviewAdmitVerdict.DenySameOrigin => "deny_same_origin",
        _ => throw new InvalidOperationException(verdict.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "toolAllowed":
                var allowed = ProjectTools.Evaluate(ParseMode(v.GetString("mode")), v.GetString("tool"), coldReview: true)
                    == ToolPolicy.AllowInProject;
                Assert.Equal(v.GetBoolean("expected"), allowed);
                break;
            case "classifyOrigin":
                var origin = ColdReviewDecisions.ClassifyOrigin(
                    v.GetBoolean("sameEndpoint"),
                    v.GetBoolean("sameFamily"));
                Assert.Equal(v.GetString("expected"), FormatOrigin(origin));
                break;
            case "gate":
                var verdict = ColdReviewDecisions.Gate(
                    v.GetBoolean("isGroup"),
                    v.GetBoolean("blocked"),
                    v.GetBoolean("degraded"),
                    v.GetBoolean("confirmDegraded"),
                    v.GetBoolean("reqOutbound"),
                    v.GetBoolean("confirmOutbound"),
                    v.GetBoolean("sameOrigin"),
                    v.GetBoolean("confirmSameOrigin"));
                Assert.Equal(v.GetString("expected"), FormatVerdict(verdict));
                break;
            default:
                throw new InvalidOperationException(op);
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(["classifyOrigin", "gate", "toolAllowed"], counts.Keys.Order());
        Assert.Equal(4 * 12, counts["toolAllowed"]);
        Assert.Equal(2 * 2, counts["classifyOrigin"]);
        Assert.Equal(256, counts["gate"]);
    }
}
