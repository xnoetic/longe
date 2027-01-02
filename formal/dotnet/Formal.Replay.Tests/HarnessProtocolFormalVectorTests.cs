using System.Text.Json;
using Formal.Vectors;
using Longe.Agent;
using Longe.Agent.Core;
using Xunit;

namespace Formal.Replay.Tests;

// Harness protocol enhancements (#60–#64): exhaustive replay over all 672 Lean vectors.
public sealed class HarnessProtocolFormalVectorTests
{
    private const string FileName = "harness-protocol-vectors.json";
    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string Label<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static string FormatResourceOutcome(ResourceOutcome outcome) => outcome.Kind switch
    {
        ResourceOutcomeKind.Next => Label(outcome.State!.Value),
        ResourceOutcomeKind.Replayed => "replayed",
        ResourceOutcomeKind.Conflict => "conflict",
        ResourceOutcomeKind.Denied => "denied",
        _ => throw new InvalidDataException("Unknown resource outcome.")
    };

    private static string FormatGrantOutcome(GrantOutcome outcome) => outcome.Kind switch
    {
        GrantOutcomeKind.Next => Label(outcome.State!.Value),
        GrantOutcomeKind.Replayed => "replayed",
        GrantOutcomeKind.Conflict => "conflict",
        GrantOutcomeKind.Denied => "denied",
        _ => throw new InvalidDataException("Unknown grant outcome.")
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        T Read<T>(string key) where T : struct, Enum =>
            Enum.GetValues<T>().Single(value => Label(value) == v.GetString(key));

        var actual = op switch
        {
            "turnEvent" => Label(HarnessDecisions.StepTurnEvent(
                Read<TurnStage>("stage"), Read<TurnEventKind>("kind"), v.GetBoolean("sameGeneration"))),
            "resource" => FormatResourceOutcome(HarnessDecisions.StepResource(
                Read<ResourceState>("state"), Read<ResourceAction>("action"),
                v.GetBoolean("hasEvidence"), v.GetBoolean("sameGeneration"))),
            "attach" => Label(HarnessDecisions.AttachCursor(
                Read<CursorRelation>("relation"), v.GetBoolean("sameGeneration"),
                v.GetBoolean("sameAttempt"))),
            "grant" => FormatGrantOutcome(HarnessDecisions.StepGrant(
                Read<GrantState>("state"), Read<GrantAction>("action"),
                v.GetBoolean("bindingsValid"))),
            "capability" => Label(HarnessDecisions.EvaluateCapability(
                Read<CapabilityAvailability>("availability"), Read<VerificationStatus>("verification"),
                Read<RequestedAction>("action"), v.GetBoolean("contextKnown"))),
            "checkpoint" => Label(HarnessDecisions.EvaluateCheckpoint(
                v.GetBoolean("toolsBalanced"), v.GetBoolean("noPendingApproval"),
                v.GetBoolean("noActiveIssuing"), v.GetBoolean("freshState"),
                v.GetBoolean("sufficientGain"), v.GetBoolean("fitsWindow"),
                v.GetBoolean("underLoopLimit"))),
            "contractProjection" => Label(ContractProjectionDecisions.EvaluateContractProjection(
                v.GetBoolean("hasActiveContract"), v.GetBoolean("hasUnverifiedWrites"),
                v.GetBoolean("hasUnresolvedDefects"), v.GetBoolean("grantValid"),
                v.GetBoolean("egressAllowed"), v.GetBoolean("summarizerClaimedPass"))),
            "effectiveVerify" => ContractProjectionDecisions.EffectiveVerifyPass(
                v.GetBoolean("hostVerified"), v.GetBoolean("summarizerClaimedPass")) ? "true" : "false",
            _ => throw new InvalidDataException("Unknown harness protocol op: " + op),
        };
        var expected = op == "effectiveVerify"
            ? (v.GetBoolean("expected") ? "true" : "false")
            : v.GetString("expected");
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void EntireDomainsIncludingInvalidInputsAreReplayed()
    {
        var cases = FormalVectors.All(FileName);
        Assert.Equal(672, cases.Count);
        Assert.Equal(72, cases.Count(v => v.Op == "turnEvent"));
        Assert.Equal(224, cases.Count(v => v.Op == "resource"));
        Assert.Equal(12, cases.Count(v => v.Op == "attach"));
        Assert.Equal(60, cases.Count(v => v.Op == "grant"));
        Assert.Equal(108, cases.Count(v => v.Op == "capability"));
        Assert.Equal(128, cases.Count(v => v.Op == "checkpoint"));
        Assert.Equal(64, cases.Count(v => v.Op == "contractProjection"));
        Assert.Equal(4, cases.Count(v => v.Op == "effectiveVerify"));
        Assert.Equal(4, Enum.GetValues<ContractProjectionVerdict>().Length);
        Assert.Equal(6, Enum.GetValues<TurnStage>().Length);
        Assert.Equal(6, Enum.GetValues<TurnEventKind>().Length);
        Assert.Equal(8, Enum.GetValues<ResourceState>().Length);
        Assert.Equal(7, Enum.GetValues<ResourceAction>().Length);
        Assert.Equal(3, Enum.GetValues<CursorRelation>().Length);
        Assert.Equal(6, Enum.GetValues<GrantState>().Length);
        Assert.Equal(5, Enum.GetValues<GrantAction>().Length);
        Assert.Equal(3, Enum.GetValues<CapabilityAvailability>().Length);
        Assert.Equal(3, Enum.GetValues<VerificationStatus>().Length);
        Assert.Equal(6, Enum.GetValues<RequestedAction>().Length);
        Assert.Equal(cases.Count, cases.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
