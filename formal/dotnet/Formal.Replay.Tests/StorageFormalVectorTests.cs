using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-26 to R-28, D-82. Every storage vector replays against the decisions the Host really uses.</summary>
public sealed class StorageFormalVectorTests
{
    private const string FileName = "storage-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static T Parse<T>(string text) where T : struct, Enum => Enum.Parse<T>(text, ignoreCase: true);
    private static string Text<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "admits":
                Assert.Equal(v.GetBoolean("expected"), StorageDecisions.Admits(
                    Parse<StorageStatus>(v.GetString("status")), Parse<StorageWork>(v.GetString("work"))));
                break;
            case "classify":
                Assert.Equal(v.GetString("expected"), Text(StorageDecisions.Classify(v.GetInt64("free"), v.GetInt64("total"))));
                break;
            case "newer":
                Assert.Equal(v.GetBoolean("expected"), StorageDecisions.Newer(v.GetInt64("generation"),
                    v.GetInt64("revision"), v.GetInt64("nextGeneration"), v.GetInt64("nextRevision")));
                break;
            case "step":
                var before = new StorageDecisions.State(v.GetBoolean("latched"), Parse<StorageReading>(v.GetString("seen")), 1);
                var reading = Parse<StorageReading>(v.GetString("reading"));
                var next = v.GetString("event") switch
                {
                    "probe" => StorageDecisions.Probe(before, reading),
                    "full" => StorageDecisions.Full(before),
                    "restart" => StorageDecisions.Restart(v.GetBoolean("kept")),
                    "recheck" => StorageDecisions.Recheck(before, v.GetInt64("since"), reading,
                        Parse<StorageCheck>(v.GetString("check"))),
                    var other => throw new InvalidOperationException(other)
                };
                Assert.Equal(v.GetString("expected"),
                    $"{(next.Latched ? "true" : "false")}/{Text(next.Seen)}/{next.Faults}/{Text(StorageDecisions.Status(next))}");
                break;
            default: throw new InvalidOperationException(op);
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(["admits", "classify", "newer", "step"], counts.Keys.Order());
        Assert.Equal(5 * 6, counts["admits"]);
        Assert.Equal(2 * 2 * 2 * 2, counts["newer"]);
        // 10 states, each with 5 readings, a failure, 2 restarts and 5 * 3 * 2 rechecks.
        Assert.Equal(10 * (5 + 1 + 2 + 5 * 3 * 2), counts["step"]);
    }
}
