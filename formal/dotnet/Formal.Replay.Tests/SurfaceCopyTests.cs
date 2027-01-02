using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

// R-104 / S-109..111. Couple the whole decision table to the actual host policy.
public sealed class SurfaceCopyTests
{
    private const string FileName = "surface-copy-vectors.json";
    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        Assert.Equal("copy",op);
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        Assert.Equal(v.GetBoolean("expected"),SurfaceCopyPolicy.Allowed(v.GetBoolean("valid"),
            v.GetBoolean("confirmed"), v.GetBoolean("writable"), v.GetBoolean("toBoard"), v.GetBoolean("selected")));
    }
}
