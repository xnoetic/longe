using System.Text.Json;
using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

// Workbench R-21..R-25 (D-32). Exhaustive replay of Formal.Liupei against real Longe.Agent.LiupeiDecisions.
public sealed class LiupeiFormalVectorTests
{
    private const string FileName = "liupei-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string Label<T>(T? item) where T : struct, Enum =>
        item.HasValue ? JsonNamingPolicy.CamelCase.ConvertName(item.Value.ToString()) : "denied";

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        T Read<T>(string key) where T : struct, Enum =>
            Enum.GetValues<T>().Single(value => Label<T>(value) == v.GetString(key));

        var actual = op switch
        {
            "evidence" => Label<EvidenceAcceptance>(LiupeiDecisions.AcceptEvidence(
                Read<EvidenceZone>("zone"), v.GetBoolean("ok"))),
            "route" => Label<RouteOutcome>(LiupeiDecisions.RouteKernel(
                Read<KernelStatus>("status"), v.GetBoolean("hasTable"))),
            "legislation" => Label<RemedyClass>(LiupeiDecisions.EvaluateLegislation(
                v.GetBoolean("criticalUnknown"), v.GetBoolean("envDeviated"),
                v.GetBoolean("abnormalOverride"), v.GetBoolean("singleTunable"),
                v.GetBoolean("dualConflict"), v.GetBoolean("equivalentPath"))),
            "contrastTie" => Label<ContrastPick>(LiupeiDecisions.ContrastTieBreak(
                v.GetBoolean("sameCostAndPower"), v.GetBoolean("dualEnabled"),
                v.GetBoolean("aDual"), v.GetBoolean("bDual"),
                v.GetBoolean("groupD"), v.GetBoolean("swapBit"))),
            "reframe" => Label(LiupeiDecisions.StepReframe(
                Read<ReframeState>("state"), v.GetBoolean("currentExhausted"),
                v.GetBoolean("hasAlternate"), v.GetBoolean("budgetOk"),
                v.GetBoolean("unknownOutcome"))),
            "rollback" => Label<RollbackState>(LiupeiDecisions.EvaluateRollback(
                v.GetBoolean("required"), v.GetBoolean("targetMatched"),
                v.GetBoolean("protectedChecked"), v.GetBoolean("stopReachable"),
                v.GetBoolean("isolationRecorded"), v.GetBoolean("reserveAvailable"))),
            "verify" => Label<VerificationVerdict>(LiupeiDecisions.VerifyNameDeedResult(
                v.GetBoolean("scopeViolated"), v.GetBoolean("versionMismatch"),
                v.GetBoolean("assertionFailed"), v.GetBoolean("rollbackUnverified"),
                v.GetBoolean("missingReceipt"), v.GetBoolean("checksIncomplete"),
                v.GetBoolean("reviewPending"))),
            "draftGate" => Label<DraftGateDecision>(LiupeiDecisions.DraftGate(
                v.GetBoolean("writeRequested"), v.GetBoolean("editorEnabled"),
                v.GetBoolean("targetAuthorized"), v.GetBoolean("rollbackVerified"),
                v.GetBoolean("scopeViolated"), v.GetBoolean("kernelAbstained"))),
            _ => throw new InvalidDataException("Unknown liupei operation: " + op),
        };
        Assert.Equal(v.GetString("expected"), actual);
    }

    [Fact]
    public void EntireDomainsAreExhaustivelyReplayed()
    {
        var cases = FormalVectors.All(FileName);
        Assert.Equal(460, cases.Count);
        Assert.Equal(4, cases.Count(v => v.Op == "evidence"));
        Assert.Equal(8, cases.Count(v => v.Op == "route"));
        Assert.Equal(64, cases.Count(v => v.Op == "legislation"));
        Assert.Equal(64, cases.Count(v => v.Op == "contrastTie"));
        Assert.Equal(64, cases.Count(v => v.Op == "reframe"));
        Assert.Equal(64, cases.Count(v => v.Op == "rollback"));
        Assert.Equal(128, cases.Count(v => v.Op == "verify"));
        Assert.Equal(64, cases.Count(v => v.Op == "draftGate"));
        Assert.Equal(2, Enum.GetValues<EvidenceZone>().Length);
        Assert.Equal(4, Enum.GetValues<KernelStatus>().Length);
        Assert.Equal(7, Enum.GetValues<RemedyClass>().Length);
        Assert.Equal(4, Enum.GetValues<ReframeState>().Length);
        Assert.Equal(3, Enum.GetValues<RollbackState>().Length);
        Assert.Equal(5, Enum.GetValues<VerificationVerdict>().Length);
        Assert.Equal(5, Enum.GetValues<DraftGateDecision>().Length);
        Assert.Equal(cases.Count, cases.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
