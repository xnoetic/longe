using Formal.Vectors;
using Longe.Agent.Core;
using Xunit;

namespace Formal.Replay.Tests;

// R-3, R-22. Replay the same policy invoked at the side-effect boundary, including stale requests.
public sealed class CommandFormalVectorTests
{
    private const string FileName = "command-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(row => row.Name == name);
        switch (op)
        {
            case "scope":
                var scope = CommandPolicy.Decide(v.GetString("mode"), v.GetBoolean("available"),
                    v.GetBoolean("request"), v.GetBoolean("matched"), v.GetBoolean("approved"));
                Assert.Equal(v.GetString("expected"), scope.ToString().ToLowerInvariant());
                break;
            case "background":
                Assert.Equal(v.GetBoolean("expected"), CommandPolicy.Background(v.GetBoolean("owned"),
                    v.GetBoolean("active"), v.GetBoolean("writable"), v.GetBoolean("room"),
                    v.GetBoolean("explicit"), v.GetBoolean("continued")));
                break;
            default: throw new InvalidOperationException(op);
        }
    }
}
