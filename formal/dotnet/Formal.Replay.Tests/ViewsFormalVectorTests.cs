using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>S-10 / R-15. Exhaustively replay every Lean view-lifecycle vector against Longe.Core.ViewLifecycle.</summary>
public sealed class ViewsFormalVectorTests
{
    private const string FileName = "views-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var vector = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        Assert.Equal("step", op);
        var phase = ViewLifecycle.ParsePhase(vector.GetString("phase"));
        var action = ViewLifecycle.ParseAction(vector.GetString("action"));
        var genMatch = vector.GetBoolean("genMatch");

        var (next, outcome) = ViewLifecycle.Step(phase, action, genMatch);
        var actual = $"{ViewLifecycle.Name(next)}/{ViewLifecycle.Name(outcome)}";
        Assert.Equal(vector.GetString("expected"), actual);
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(new[] { "step" }, counts.Keys);
        // 4 phases * 4 actions * 2 genMatch = 32
        Assert.Equal(4 * 4 * 2, counts["step"]);
    }
}
