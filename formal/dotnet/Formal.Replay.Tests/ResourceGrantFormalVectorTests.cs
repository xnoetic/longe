using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>M6 #136, D-68, D-71 §7, D-105; M15 #336 (M15-4 optional search + ranged readItem).
/// D-130, R-67. Exhaustive replay of 2,592 grant and bundled-read vectors on ResourceGrantPolicy.</summary>
public sealed class ResourceGrantFormalVectorTests
{
    private const string FileName = "resource-grant-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select((v, index) => new object[] { index, v.Op, v.Name });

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

    private static ResourceReadOp ParseReadOp(string text) => text switch
    {
        "readContainer" => ResourceReadOp.ReadContainer,
        "readItem" => ResourceReadOp.ReadItem,
        "search" => ResourceReadOp.Search,
        "writeAttempt" => ResourceReadOp.WriteAttempt,
        _ => throw new InvalidOperationException(text)
    };

    private static string FormatRangeVerdict(ResourceRangeVerdict verdict) => verdict switch
    {
        ResourceRangeVerdict.Valid => "valid",
        ResourceRangeVerdict.InvalidNegative => "invalid_negative",
        ResourceRangeVerdict.InvalidOrder => "invalid_order",
        ResourceRangeVerdict.InvalidPastEnd => "invalid_past_end",
        ResourceRangeVerdict.InvalidSurrogateSplit => "invalid_surrogate_split",
        _ => throw new InvalidOperationException(verdict.ToString())
    };

    private static string FormatMergeVerdict(ResourceChunkMergeVerdict verdict) => verdict switch
    {
        ResourceChunkMergeVerdict.AllowConcat => "allow_concat",
        ResourceChunkMergeVerdict.ResetOnDigestChange => "reset_on_digest_change",
        ResourceChunkMergeVerdict.DenyInvalidRange => "deny_invalid_range",
        _ => throw new InvalidOperationException(verdict.ToString())
    };

    private static string FormatProbeOutcome(ResourceProbeOutcome outcome) => outcome switch
    {
        ResourceProbeOutcome.Allow => "allow",
        ResourceProbeOutcome.Missing => "missing",
        ResourceProbeOutcome.ProviderStopped => "provider_stopped",
        ResourceProbeOutcome.DenyWrite => "deny_write",
        ResourceProbeOutcome.DenyCapability => "deny_capability",
        _ => throw new InvalidOperationException(outcome.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(int index, string op, string name)
    {
        var v = FormalVectors.All(FileName)[index];
        Assert.Equal(op, v.Op);
        Assert.Equal(name, v.Name);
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
            case "checkRange":
                Assert.Equal(v.GetString("expected"), FormatRangeVerdict(ResourceGrantPolicy.CheckRange(
                    v.GetBoolean("startNonNeg"),
                    v.GetBoolean("endGeStart"),
                    v.GetBoolean("startWithinTotal"),
                    v.GetBoolean("boundarySafe"))));
                break;
            case "mergeChunk":
                Assert.Equal(v.GetString("expected"), FormatMergeVerdict(ResourceGrantPolicy.MergeChunk(
                    v.GetBoolean("rangeOk"),
                    v.GetBoolean("contiguous"),
                    v.GetBoolean("sameWholeDigest"))));
                break;
            case "authorizeOp":
                Assert.Equal(v.GetString("expected"), FormatProbeOutcome(ResourceGrantPolicy.AuthorizeOp(
                    ParseReadOp(v.GetString("readOp")),
                    v.GetBoolean("grantActive"),
                    v.GetBoolean("wiringConfirmed"),
                    v.GetBoolean("sameContainer"),
                    v.GetBoolean("sameExecutor"),
                    v.GetBoolean("capSupported"),
                    v.GetBoolean("providerUp"),
                    v.GetBoolean("remoteVisible"))));
                break;
            case "exposeTool":
                Assert.Equal(v.GetBoolean("expected"), ResourceGrantPolicy.ExposeTool(
                    v.GetBoolean("grantActive"),
                    v.GetBoolean("wiringConfirmed"),
                    v.GetBoolean("sameExecutor"),
                    v.GetBoolean("capDeclared")));
                break;
            case "deliverEgress":
                Assert.Equal(v.GetBoolean("expected"), ResourceGrantPolicy.DeliverEgress(
                    v.GetBoolean("revoked"),
                    v.GetBoolean("wiringConfirmed"),
                    v.GetBoolean("sameSession"),
                    v.GetBoolean("sameAppIdentity"),
                    v.GetBoolean("sameAppGeneration"),
                    v.GetBoolean("sameResourceId"),
                    v.GetBoolean("egressAllowed"),
                    v.GetBoolean("hostPointerOnly")));
                break;
            case "exposeBundledRead":
                Assert.Equal(v.GetBoolean("expected"), ResourceGrantPolicy.ExposeBundledRead(
                    v.GetBoolean("isBundled"),
                    v.GetBoolean("wiringConfirmed"),
                    v.GetBoolean("modeIsDefault"),
                    v.GetBoolean("isLongeExecutor"),
                    v.GetBoolean("notIncognito"),
                    v.GetBoolean("dialogueSupportsTools")));
                break;
            case "visibleBundledContainer":
                Assert.Equal(v.GetBoolean("expected"), ResourceGrantPolicy.VisibleBundledContainer(
                    v.GetBoolean("containerBlocked"),
                    v.GetBoolean("isSecret"),
                    v.GetBoolean("modelAllowsSecret")));
                break;
            case "authorizeBundledOp":
                Assert.Equal(v.GetString("expected"), FormatProbeOutcome(ResourceGrantPolicy.AuthorizeBundledOp(
                    ParseReadOp(v.GetString("readOp")),
                    v.GetBoolean("isBundled"),
                    v.GetBoolean("wiringConfirmed"),
                    v.GetBoolean("modeIsDefault"),
                    v.GetBoolean("containerBlocked"),
                    v.GetBoolean("isLongeExecutor"),
                    v.GetBoolean("notIncognito"),
                    v.GetBoolean("capSupported"),
                    v.GetBoolean("providerUp"))));
                break;
            case "deliverBundledEgress":
                Assert.Equal(v.GetBoolean("expected"), ResourceGrantPolicy.DeliverBundledEgress(
                    v.GetBoolean("wiringConfirmed"),
                    v.GetBoolean("modeStillDefault"),
                    v.GetBoolean("containerBlocked"),
                    v.GetBoolean("sameSession"),
                    v.GetBoolean("sameAppIdentity"),
                    v.GetBoolean("sameAppGeneration"),
                    v.GetBoolean("egressAllowed"),
                    v.GetBoolean("hostPointerOnly")));
                break;
            default:
                throw new InvalidOperationException(op);
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal([
            "authorizeBundledOp", "authorizeOp", "authorizeRead", "bindingsMatch", "checkRange",
            "deliverBundledEgress", "deliverEgress", "deliverResult",
            "exposeBundledRead", "exposeContainer", "exposeTool", "mergeChunk", "visibleBundledContainer"
        ], counts.Keys.Order());
        Assert.Equal(256, counts["bindingsMatch"]);
        Assert.Equal(6 * 2 * 2 * 2 * 2, counts["authorizeRead"]);
        Assert.Equal(64, counts["deliverResult"]);
        Assert.Equal(16, counts["exposeContainer"]);
        Assert.Equal(16, counts["checkRange"]);
        Assert.Equal(8, counts["mergeChunk"]);
        Assert.Equal(4 * 128, counts["authorizeOp"]);
        Assert.Equal(16, counts["exposeTool"]);
        Assert.Equal(256, counts["deliverEgress"]);
        Assert.Equal(64, counts["exposeBundledRead"]);
        Assert.Equal(8, counts["visibleBundledContainer"]);
        Assert.Equal(4 * 256, counts["authorizeBundledOp"]);
        Assert.Equal(256, counts["deliverBundledEgress"]);
        Assert.Equal(2592, counts.Values.Sum());
    }
}
