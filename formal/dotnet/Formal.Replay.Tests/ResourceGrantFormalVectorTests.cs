using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>M6 #136, D-68, D-71 §7, D-105. Exhaustive replay of Formal.ResourceGrant on ResourceGrantPolicy.</summary>
public sealed class ResourceGrantFormalVectorTests
{
    private const string FileName = "resource-grant-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static GrantState ParseState(string text) => text switch
    {
        "pending" => GrantState.Pending,
        "approved" => GrantState.Approved,
        "consumed" => GrantState.Consumed,
        "revoked" => GrantState.Revoked,
        "expired" => GrantState.Expired,
        "rejected" => GrantState.Rejected,
        _ => throw new InvalidOperationException(text)
    };

    private static string FormatVerdict(ResourceReadVerdict verdict) => verdict switch
    {
        ResourceReadVerdict.AllowConsume => "allow_consume",
        ResourceReadVerdict.DenyWrite => "deny_write",
        ResourceReadVerdict.DenyCrossResource => "deny_cross_resource",
        ResourceReadVerdict.DenyCrossExecutor => "deny_cross_executor",
        ResourceReadVerdict.DenyBinding => "deny_binding",
        ResourceReadVerdict.DenyState => "deny_state",
        _ => throw new InvalidOperationException(verdict.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "bindingsMatch":
                Assert.Equal(v.GetBoolean("expected"), ResourceGrantPolicy.BindingsMatch(
                    v.GetBoolean("sameSession"),
                    v.GetBoolean("sameAppIdentity"),
                    v.GetBoolean("sameAppGeneration"),
                    v.GetBoolean("sameResourceId"),
                    v.GetBoolean("isReadAction"),
                    v.GetBoolean("sameExecutor"),
                    v.GetBoolean("wiringUsable"),
                    v.GetBoolean("snapshotValid")));
                break;
            case "authorizeRead":
                Assert.Equal(v.GetString("expected"), FormatVerdict(ResourceGrantPolicy.AuthorizeRead(
                    ParseState(v.GetString("state")),
                    v.GetBoolean("bindingsOk"),
                    v.GetBoolean("isReadAction"),
                    v.GetBoolean("sameResourceId"),
                    v.GetBoolean("sameExecutor"))));
                break;
            case "deliverResult":
                Assert.Equal(v.GetBoolean("expected"), ResourceGrantPolicy.DeliverResult(
                    v.GetBoolean("revoked"),
                    v.GetBoolean("wiringUsable"),
                    v.GetBoolean("sameSession"),
                    v.GetBoolean("sameAppIdentity"),
                    v.GetBoolean("sameAppGeneration"),
                    v.GetBoolean("sameResourceId")));
                break;
            case "exposeContainer":
                Assert.Equal(v.GetBoolean("expected"), ResourceGrantPolicy.ExposeContainer(
                    v.GetBoolean("granted"),
                    v.GetBoolean("sameResourceId"),
                    v.GetBoolean("revoked"),
                    v.GetBoolean("sameAppGeneration")));
                break;
            default:
                throw new InvalidOperationException(op);
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(["authorizeRead", "bindingsMatch", "deliverResult", "exposeContainer"], counts.Keys.Order());
        Assert.Equal(256, counts["bindingsMatch"]);
        Assert.Equal(6 * 2 * 2 * 2 * 2, counts["authorizeRead"]);
        Assert.Equal(64, counts["deliverResult"]);
        Assert.Equal(16, counts["exposeContainer"]);
    }
}
