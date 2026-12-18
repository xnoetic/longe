using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-16..R-21. Replay Formal.Dependencies on the shipped Longe.Core.Dependencies.</summary>
public sealed class DependenciesFormalVectorTests
{
    private const string FileName = "dependencies-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    internal static Requirement[] Deps(JsonElement list) =>
        list.EnumerateArray().Select(d => new Requirement(d.GetProperty("target").GetString()!,
            VersionRange.ParseDependency(d.GetProperty("range").GetString()) ?? throw new InvalidDataException("range")))
            .ToArray();

    internal static DependencyNode[] World(JsonElement list) =>
        list.EnumerateArray().Select(a => new DependencyNode(a.GetProperty("id").GetString()!,
            a.GetProperty("state").GetString()!, a.GetProperty("pending").GetBoolean(),
            Version3.Parse(a.GetProperty("version").GetString())!.Value, Deps(a.GetProperty("deps")),
            a.GetProperty("dev").GetBoolean())).ToArray();

    internal static string States(IEnumerable<DependencyNode> world) =>
        string.Join(",", world.Select(n => $"{n.Id}={n.State}" + (n.Pending ? "+pending" : "")));

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        var world = World(v.Get("world"));
        switch (op)
        {
            case "judge":
                var verdict = v.GetString("act") == "activate" ?
                    Dependencies.JudgeActivation(world, v.GetString("app"), new DependencyCandidate(
                        Version3.Parse(v.GetString("version"))!.Value, Deps(v.Get("deps")), v.GetBoolean("dev"))) :
                    Dependencies.JudgeDeactivation(world, v.GetString("app"));
                Assert.Equal(v.GetString("expected"), verdict.Ok ? "OK" : verdict.Code + ":" + string.Join(",", verdict.Detail));
                break;
            case "recheck":
                var failing = v.Get("failing").EnumerateArray().Select(e => e.GetString()!).ToHashSet();
                Assert.Equal(v.GetString("expected"), States(Dependencies.Recheck(world, n => !failing.Contains(n.Id))));
                break;
            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed() =>
        Assert.Equal(new[] { "judge", "recheck" }, FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray());
}
