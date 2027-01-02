using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

// R-105 / S-112..S-113. Exhaustive replay of 3-open prompt & mechanical packaging gates.
public sealed class SurfaceAppTests
{
    private const string FileName = "surface-app-vectors.json";
    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "prompt":
                Assert.Equal(v.GetBoolean("expected"), SurfaceAppPolicy.ShouldPrompt(
                    v.GetBoolean("interactive"), v.GetInt32("opens"),
                    v.GetBoolean("dismissed"), v.GetBoolean("installed")));
                break;
            case "pack":
                var expected = v.Expected;
                var t = v.GetBoolean("trustedUi");
                var valid = v.GetBoolean("validSurface");
                var inter = v.GetBoolean("interactive");
                var w = v.GetBoolean("writable");
                var p = v.GetBoolean("packAvailable");
                var c = v.GetBoolean("confirmed");
                Assert.Equal(expected.GetProperty("canPack").GetBoolean(),
                    SurfaceAppPolicy.CanPack(t, valid, inter, w, p));
                Assert.Equal(expected.GetProperty("canInstall").GetBoolean(),
                    SurfaceAppPolicy.CanInstall(t, valid, inter, w, p, c));
                break;
            default:
                Assert.Fail("Unexpected op: " + op);
                break;
        }
    }
}
