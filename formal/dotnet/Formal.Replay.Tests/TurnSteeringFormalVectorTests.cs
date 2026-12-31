using System.Text.Json;
using Formal.Vectors;
using Longe.Agent.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Workbench R-2/R-3/R-10/R-16/R-17/R-25/R-51, D-109 (#278). Exhaustive & trace replay of TurnSteeringCore.</summary>
public sealed class TurnSteeringFormalVectorTests
{
    private const string FileName = "turn-steering-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string Camel<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static T ParseEnum<T>(string text) where T : struct, Enum =>
        Enum.GetValues<T>().Single(v => Camel(v) == text);

    private static SteerBoundaryFacts ParseBoundary(JsonElement obj) => new(
        ToolsBalanced: obj.GetProperty("toolsBalanced").GetBoolean(),
        NoPendingApproval: obj.GetProperty("noPendingApproval").GetBoolean(),
        NoActiveIssuing: obj.GetProperty("noActiveIssuing").GetBoolean(),
        NotStreaming: obj.GetProperty("notStreaming").GetBoolean(),
        NotWaitingPlan: obj.GetProperty("notWaitingPlan").GetBoolean());

    private static SteerAuthority ParseAuthority(JsonElement obj) => new(
        AccessMode: obj.GetProperty("accessMode").GetInt32(),
        ApprovedGrants: obj.GetProperty("approvedGrants").GetInt32(),
        ModelId: obj.GetProperty("modelId").GetInt32(),
        DestinationId: obj.GetProperty("destinationId").GetInt32());

    private static SteerEvent ParseEvent(JsonElement obj) => obj.GetProperty("kind").GetString() switch
    {
        "accept" => new AcceptSteerEvent(
            new SteerEntry(obj.GetProperty("requestId").GetInt32(), obj.GetProperty("fingerprint").GetInt32()),
            obj.GetProperty("validBinding").GetBoolean()),
        "deliver" => new DeliverSteersEvent(
            ParseBoundary(obj.GetProperty("boundary")),
            obj.GetProperty("step").GetInt32(),
            obj.GetProperty("validEgress").GetBoolean()),
        "setPhase" => new SetPhaseSteerEvent(
            ParseEnum<SteerTurnPhase>(obj.GetProperty("phase").GetString()!),
            ParseEnum<SteerWaitKind>(obj.GetProperty("wait").GetString()!)),
        "terminate" => new TerminateSteerEvent(
            ParseEnum<SteerTurnPhase>(obj.GetProperty("phase").GetString()!)),
        var other => throw new InvalidOperationException($"Unknown steer event kind: {other}")
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "decideAccept":
            {
                var actual = TurnSteeringCore.DecideAccept(
                    ParseEnum<SeenSteerKind>(v.GetString("seen")),
                    ParseEnum<SteerExecutorKind>(v.GetString("executor")),
                    ParseEnum<SteerSlot>(v.GetString("slot")),
                    v.GetBoolean("validBinding"),
                    v.GetBoolean("queueFull"));
                Assert.Equal(v.GetString("expected"), Camel(actual));
                break;
            }
            case "isSafeBoundary":
            {
                var actual = TurnSteeringCore.IsSafeBoundary(
                    ParseEnum<SteerSlot>(v.GetString("slot")),
                    new SteerBoundaryFacts(
                        v.GetBoolean("toolsBalanced"),
                        v.GetBoolean("noPendingApproval"),
                        v.GetBoolean("noActiveIssuing"),
                        v.GetBoolean("notStreaming"),
                        v.GetBoolean("notWaitingPlan")));
                Assert.Equal(v.GetBoolean("expected"), actual);
                break;
            }
            case "decideDeliver":
            {
                var actual = TurnSteeringCore.DecideDeliver(
                    v.GetBoolean("hasQueued"),
                    v.GetBoolean("safeBoundary"),
                    v.GetBoolean("validEgress"));
                Assert.Equal(v.GetString("expected"), Camel(actual));
                break;
            }
            case "trace":
            {
                var initial = TurnSteeringCore.InitTurn(
                    ParseEnum<SteerExecutorKind>(v.GetString("executor")),
                    ParseAuthority(v.Get("authority")));
                var events = v.Get("events").EnumerateArray().Select(ParseEvent).ToArray();
                var actual = TurnSteeringCore.Run(initial, events);
                var expected = v.Expected;
                Assert.Equal(expected.GetProperty("phase").GetString(), Camel(actual.Phase));
                Assert.Equal(expected.GetProperty("wait").GetString(), Camel(actual.Wait));
                Assert.Equal(ParseAuthority(expected.GetProperty("authority")), actual.Authority);
                Assert.Equal(
                    expected.GetProperty("queue").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                    actual.Queue.Select(e => e.RequestId).ToArray());
                Assert.Equal(
                    expected.GetProperty("delivered").EnumerateArray()
                        .Select(x => (x.GetProperty("requestId").GetInt32(), x.GetProperty("step").GetInt32())).ToArray(),
                    actual.Delivered.Select(d => (d.Entry.RequestId, d.Step)).ToArray());
                Assert.Equal(
                    expected.GetProperty("notDelivered").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                    actual.NotDelivered.Select(e => e.RequestId).ToArray());
                Assert.Equal(expected.GetProperty("newTurnsStarted").GetInt32(), actual.NewTurnsStarted);
                break;
            }
            default:
                throw new InvalidOperationException($"Unknown turn-steering op: {op}");
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(["decideAccept", "decideDeliver", "isSafeBoundary", "trace"], counts.Keys.Order());
        Assert.Equal(3 * 3 * 9 * 2 * 2, counts["decideAccept"]);
        Assert.Equal(9 * 32, counts["isSafeBoundary"]);
        Assert.Equal(8, counts["decideDeliver"]);
        Assert.Equal(16, counts["trace"]);
    }
}
