using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Collaboration CR-21..CR-23 · #70. Replay of CapabilityEconomy Lean vectors against real decisions.</summary>
public sealed class CapabilityEconomyFormalVectorTests
{
    private const string FileName = "capability-economy-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string Snake(string pascal) =>
        string.Concat(pascal.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "graphEdgeGrantsAuthority":
                Assert.Equal(v.GetBoolean("expected"),
                    CapabilityEconomyDecisions.GraphEdgeGrantsAuthority(v.GetBoolean("edgeExists")));
                break;
            case "capabilityVisibleOnRebuild":
                Assert.Equal(v.GetBoolean("expected"),
                    CapabilityEconomyDecisions.CapabilityVisibleOnRebuild(
                        v.GetBoolean("approved"),
                        v.GetBoolean("revoked"),
                        v.GetBoolean("scopeMatch"),
                        v.GetBoolean("digestAuthorized"),
                        v.GetBoolean("snapshotValid")));
                break;
            case "evaluateHeteroRecord":
                var hetero = CapabilityEconomyDecisions.EvaluateHeteroRecord(
                    v.GetBoolean("smartRoutingDisabled"),
                    v.GetBoolean("actualSpendZero"),
                    v.GetBoolean("realRevenueZero"),
                    v.GetBoolean("modelMatchesPin"),
                    v.GetBoolean("switchAuthorized"));
                Assert.Equal(v.GetString("expected"), Snake(hetero.ToString()));
                break;
            case "evaluateEmergenceProposal":
                var emergence = CapabilityEconomyDecisions.EvaluateEmergenceProposal(
                    v.GetBoolean("proposerSelfAppoints"),
                    v.GetBoolean("escalatesPrivilege"),
                    v.GetBoolean("exceedsBaselineBudget"),
                    v.GetBoolean("proposalNetGain"));
                Assert.Equal(v.GetString("expected"), Snake(emergence.ToString()));
                break;
            case "evaluateShadowEconomyStep":
                var shadow = CapabilityEconomyDecisions.EvaluateShadowEconomyStep(
                    v.GetBoolean("realWalletEnabled"),
                    v.GetBoolean("actualSpendZero"),
                    v.GetBoolean("realRevenueZero"),
                    v.GetBoolean("withinBudgetCap"),
                    v.GetBoolean("receiptReconciled"),
                    v.GetBoolean("alreadyHalted"));
                Assert.Equal(v.GetString("expected"), Snake(shadow.ToString()));
                break;
            default:
                throw new InvalidOperationException(op);
        }
    }
}
