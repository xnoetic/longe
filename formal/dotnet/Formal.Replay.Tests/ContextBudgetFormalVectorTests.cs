using Formal.Vectors;
using Longe.Agent.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Workbench D-111 · R-9 · R-10 (#299, #300, #301). Full replay of Formal.ContextBudget vectors.</summary>
public sealed class ContextBudgetFormalVectorTests
{
    private const string FileName = "context-budget-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static OverflowCode ParseOverflowCode(string text) => text switch
    {
        "capacity_no_output" => OverflowCode.CapacityNoOutput,
        "truncated_max_tokens" => OverflowCode.TruncatedMaxTokens,
        "other" => OverflowCode.Other,
        _ => throw new InvalidOperationException(text)
    };

    private static string FormatOverflowDecision(OverflowDecision decision) => decision switch
    {
        OverflowDecision.RecoverOnce => "recover_once",
        OverflowDecision.Stop => "stop",
        _ => throw new InvalidOperationException(decision.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "evaluateBudget":
            {
                var actual = ContextBudgetCore.EvaluateBudget(
                    v.GetInt32("capacity"),
                    v.GetInt32("declaredMaxOutput"),
                    v.GetInt32("estimatedInput"));
                var exp = v.Expected;
                Assert.Equal(exp.GetProperty("declaredCeiling").GetInt32(), actual.DeclaredCeiling);
                Assert.Equal(exp.GetProperty("outputFloor").GetInt32(), actual.OutputFloor);
                Assert.Equal(exp.GetProperty("safetyMargin").GetInt32(), actual.SafetyMargin);
                Assert.Equal(exp.GetProperty("fixedHeadroom").GetInt32(), actual.FixedHeadroom);
                Assert.Equal(exp.GetProperty("effectiveMaxInput").GetInt32(), actual.EffectiveMaxInput);
                Assert.Equal(exp.GetProperty("fits").GetBoolean(), actual.Fits);
                Assert.Equal(exp.GetProperty("effectiveMaxTokens").GetInt32(), actual.EffectiveMaxTokens);
                Assert.Equal(exp.GetProperty("wasClamped").GetBoolean(), actual.WasClamped);
                break;
            }
            case "overflowEntryAllowed":
            {
                var actual = ContextBudgetCore.OverflowEntryAllowed(
                    ParseOverflowCode(v.GetString("code")),
                    v.GetBoolean("wasClamped"),
                    v.GetBoolean("settled"));
                Assert.Equal(v.GetBoolean("expected"), actual);
                break;
            }
            case "decideOverflowRecovery":
            {
                var actual = ContextBudgetCore.DecideOverflowRecovery(
                    ParseOverflowCode(v.GetString("code")),
                    v.GetBoolean("wasClamped"),
                    v.GetBoolean("settled"),
                    v.GetBoolean("alreadyRecovered"),
                    v.GetBoolean("allowRetry"),
                    v.GetBoolean("underRetryBudget"),
                    v.GetBoolean("allowsAutomatic"),
                    v.GetBoolean("cancelled"),
                    v.GetBoolean("revoked"),
                    v.GetBoolean("coldRecovery"),
                    v.GetBoolean("hasSafeBoundary"),
                    v.GetBoolean("compactionSaved"),
                    v.GetBoolean("postCompactionFits"));
                Assert.Equal(v.GetString("expected"), FormatOverflowDecision(actual));
                break;
            }
            case "computeRetainBudgetTokens":
            {
                var actual = ContextBudgetCore.ComputeRetainBudgetTokens(v.GetInt32("effectiveMaxInput"));
                Assert.Equal(v.GetInt32("expected"), actual);
                break;
            }
            case "selectRetainedTailCount":
            {
                var rows = v.Get("rows").EnumerateArray()
                    .Select(r => new RetainRow(
                        r.GetProperty("tokens").GetInt32(),
                        r.GetProperty("safeSplitBefore").GetBoolean()))
                    .ToArray();
                var actual = ContextBudgetCore.SelectRetainedTailCount(rows, v.GetInt32("budgetTokens"));
                Assert.Equal(v.GetInt32("expected"), actual);
                break;
            }
            default:
                throw new InvalidOperationException(op);
        }
    }

    [Fact]
    public void AllOpsReplayedWithExactCoverage()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(
            ["computeRetainBudgetTokens", "decideOverflowRecovery", "evaluateBudget", "overflowEntryAllowed", "selectRetainedTailCount"],
            counts.Keys.Order());
        Assert.Equal(12, counts["overflowEntryAllowed"]);
        Assert.True(counts["evaluateBudget"] >= 40);
        Assert.True(counts["decideOverflowRecovery"] >= 25);
        Assert.True(counts["computeRetainBudgetTokens"] >= 15);
        Assert.True(counts["selectRetainedTailCount"] >= 12);
    }
}
