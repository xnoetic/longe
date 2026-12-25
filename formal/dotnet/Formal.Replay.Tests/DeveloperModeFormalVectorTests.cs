using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-22, R-23, R-47. Replay Formal.DeveloperMode on the shipped Longe.Core.DeveloperMode.</summary>
public sealed class DeveloperModeFormalVectorTests
{
    private const string FileName = "developer-mode-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        switch (op)
        {
            case "switch":
                var (mode, world, outcome, detail) = DeveloperMode.Switch(v.GetBoolean("mode"),
                    DependenciesFormalVectorTests.World(v.Get("world")), v.GetString("who") == "owner",
                    v.GetBoolean("confirmed"), v.GetString("request") == "on");
                var shown = outcome == "PENDING" ? "PENDING:" + string.Join(",", detail) : outcome;
                Assert.Equal(v.GetString("expected"),
                    $"{shown}|mode={(mode ? "true" : "false")}|{DependenciesFormalVectorTests.States(world)}");
                break;
            case "version":
                Assert.Equal(v.GetString("expected"), DeveloperMode.VersionGate(v.GetBoolean("mode"),
                    Version3.Parse(v.GetString("current"))!.Value, Version3.Parse(v.GetString("candidate"))!.Value,
                    v.GetBoolean("sameDigest")));
                break;
            case "relies":
                var signer = v.GetString("signer") switch
                {
                    "bundled" => Signer.Bundled,
                    "local" => Signer.Local,
                    _ => Signer.Unknown
                };
                Assert.Equal(v.Get("expected").GetBoolean(), DeveloperMode.ReliesOnMode(signer,
                    v.Get("experimental").EnumerateArray().Select(e => e.GetString()!).ToArray()));
                break;
            case "boot":
                Assert.Equal(v.Get("expected").GetBoolean(), DeveloperMode.Boot(
                    Enum.Parse<DeveloperModeStored>(v.GetString("stored"), ignoreCase: true)));
                break;
            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed() =>
        Assert.Equal(new[] { "switch", "version", "relies", "boot" }, FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray());
}
