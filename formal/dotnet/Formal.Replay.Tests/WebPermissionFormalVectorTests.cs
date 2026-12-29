using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

// S-13, R-5, R-22. The exact same gate is used before connecting and on delivery.
public sealed class WebPermissionFormalVectorTests
{
    private const string FileName = "web-permission-vectors.json";

    [Fact]
    public void ExhaustivePermissionMatrixMatchesLean()
    {
        var vectors = FormalVectors.All(FileName).ToArray();
        Assert.Equal(64, vectors.Length);
        foreach (var v in vectors)
        {
            Assert.Equal("decideWeb", v.Op);
            var mode = WebPermission.Decide(v.GetBoolean("configured"), v.GetBoolean("eligible"),
                v.GetBoolean("current"), v.GetBoolean("readProject"), v.GetBoolean("sessionGrant"), v.GetBoolean("exactGrant"));
            Assert.Equal(v.GetString("expected"), mode.ToString());
        }
    }
}
