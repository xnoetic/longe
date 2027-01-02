using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

// R-68. All 16 input combinations for each of the two independent decisions.
public sealed class GeneratedUiTests
{
    private const string FileName = "generated-ui-vectors.json";
    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "offer":
                Assert.Equal(v.GetBoolean("expected"), GeneratedUiPolicy.Offer(v.GetBoolean("desktop"),
                    v.GetBoolean("builtin"), v.GetBoolean("dialogue"), v.GetBoolean("answer")));
                break;
            case "decide":
                var result = GeneratedUiPolicy.Decide(v.GetBoolean("live"), v.GetBoolean("valid"),
                    v.GetBoolean("retried"), v.GetBoolean("budget"));
                Assert.Equal(v.GetString("expected"), result.ToString().ToLowerInvariant());
                break;
            default: throw new InvalidDataException(op);
        }
    }
}
