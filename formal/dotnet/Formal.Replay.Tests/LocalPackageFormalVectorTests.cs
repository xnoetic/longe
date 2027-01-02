using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-22. Replay Formal.LocalPackage on the shipped Longe.Core.LocalPackage.</summary>
public sealed class LocalPackageFormalVectorTests
{
    private const string FileName = "local-package-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        Assert.Equal("version", op);
        Assert.Equal(v.GetString("expected"), LocalPackage.VersionGate(
            Version3.Parse(v.GetString("current"))!.Value, Version3.Parse(v.GetString("candidate"))!.Value,
            v.GetBoolean("sameDigest")));
    }
}
