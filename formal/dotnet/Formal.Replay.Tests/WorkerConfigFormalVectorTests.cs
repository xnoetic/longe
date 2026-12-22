using Formal.Vectors;
using Longe.Worker.Policy;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>
/// Worker R-4, R-5, D-88, D-90 Q2 (#184, #188). Exhaustive replay of all 300 Lean vectors in
/// <c>worker-config-vectors.json</c> against <see cref="WorkerConfigPolicy"/>.
/// </summary>
public sealed class WorkerConfigFormalVectorTests
{
    private const string FileName = "worker-config-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string FormatSubmitDecision(WorkerSubmitDecision decision) => decision switch
    {
        WorkerSubmitDecision.Accept => "accept",
        WorkerSubmitDecision.RejectStaleCatalog => "reject_stale_catalog",
        WorkerSubmitDecision.RejectDigestMismatch => "reject_digest_mismatch",
        _ => throw new InvalidOperationException(decision.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "submit":
                var actualSubmit = WorkerConfigPolicy.CheckSubmit(
                    v.GetInt64("submittedCatalogRev"),
                    v.GetInt64("currentCatalogRev"),
                    v.GetBoolean("digestMatch"));
                Assert.Equal(v.GetString("expected"), FormatSubmitDecision(actualSubmit));
                break;

            case "effective_text_rev":
                var dummyBoundary = new WorkerBoundaryPolicy(true, true, 3, false, false);
                var actualRev = WorkerConfigPolicy.EffectiveTextRev(
                    new WorkerInFlightTurn(v.GetInt64("acceptedTextRev"), dummyBoundary),
                    new WorkerLiveConfig(v.GetInt64("currentTextRev"), dummyBoundary));
                Assert.Equal(v.GetInt64("expected"), actualRev);
                break;

            case "effective_boundary":
                var accepted = new WorkerBoundaryPolicy(
                    v.GetBoolean("acceptedToolAllowed"),
                    v.GetBoolean("acceptedProviderEnabled"),
                    v.GetInt32("acceptedSourceEgressCap"),
                    v.GetBoolean("acceptedCrossClientSessionRead"),
                    v.GetBoolean("acceptedPersonalMcpEnabled"));
                var current = new WorkerBoundaryPolicy(
                    v.GetBoolean("currentToolAllowed"),
                    v.GetBoolean("currentProviderEnabled"),
                    v.GetInt32("currentSourceEgressCap"),
                    v.GetBoolean("currentCrossClientSessionRead"),
                    v.GetBoolean("currentPersonalMcpEnabled"));
                var actualBoundary = WorkerConfigPolicy.EffectiveBoundary(accepted, current);
                var expectedObj = v.Expected;
                Assert.Equal(expectedObj.GetProperty("toolAllowed").GetBoolean(), actualBoundary.ToolAllowed);
                Assert.Equal(expectedObj.GetProperty("providerEnabled").GetBoolean(), actualBoundary.ProviderEnabled);
                Assert.Equal(expectedObj.GetProperty("sourceEgressCap").GetInt32(), actualBoundary.SourceEgressCap);
                Assert.Equal(expectedObj.GetProperty("crossClientSessionRead").GetBoolean(), actualBoundary.CrossClientSessionRead);
                Assert.Equal(expectedObj.GetProperty("personalMcpEnabled").GetBoolean(), actualBoundary.PersonalMcpEnabled);
                break;

            case "fixed_header_budget":
                var actualBudget = WorkerConfigPolicy.CheckFixedHeaderBudget(
                    v.GetInt64("layer0Bytes"),
                    v.GetInt64("layer1Bytes"),
                    v.GetInt64("alwaysOnSkillBytes"),
                    v.GetInt64("effectiveMaxInputBytes"),
                    v.GetInt64("maxFixedBytes"));
                Assert.Equal(v.GetBoolean("expected"), actualBudget);
                break;

            case "publish_budget":
                var windows = v.Get("aliasMinWindows")
                    .EnumerateArray()
                    .Select(e => e.GetInt64())
                    .ToArray();
                var actualPublish = WorkerConfigPolicy.CheckProfilePublish(
                    v.GetInt64("fixedBytes"),
                    v.GetInt64("maxFixedBytes"),
                    windows);
                Assert.Equal(v.GetBoolean("expected"), actualPublish);
                break;

            default:
                throw new InvalidOperationException($"Unknown worker-config op: {op}");
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var all = FormalVectors.All(FileName);
        Assert.Equal(300, all.Count);
        var counts = all.GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(
            ["effective_boundary", "effective_text_rev", "fixed_header_budget", "publish_budget", "submit"],
            counts.Keys.Order());
        Assert.Equal(32, counts["submit"]);
        Assert.Equal(12, counts["effective_text_rev"]);
        Assert.Equal(192, counts["effective_boundary"]);
        Assert.Equal(24, counts["fixed_header_budget"]);
        Assert.Equal(40, counts["publish_budget"]);
        Assert.Equal(3, Enum.GetValues<WorkerSubmitDecision>().Length);
        Assert.Equal(all.Count, all.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
