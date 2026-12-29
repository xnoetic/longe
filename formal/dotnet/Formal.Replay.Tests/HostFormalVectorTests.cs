using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Run the shipped decision functions on every distinct Lean case, including all rejections.</summary>
public sealed class HostFormalVectorTests
{
    private const string FileName = "host-vectors.json";
    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var vector = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        string S(string key) => vector.GetString(key);
        bool B(string key) => vector.GetBoolean(key);

        switch (op)
        {
            case "startup":
                Assert.Equal(S("expected"), Lifecycle.Startup(S("state")));
                break;
            case "home":
                Assert.Equal(S("expected"), Lifecycle.Home(S("state"), B("trusted"), B("running")));
                break;
            case "beside":
                Assert.Equal(B("expected"), Lifecycle.Beside(S("home"), S("state"), B("trusted")));
                break;
            case "transition":
                var target = Lifecycle.Transition(S("from"), S("action"), S("actor"), B("ok"));
                var generation = Lifecycle.Advance(8, target, B("ok"));
                Assert.Equal(S("expected"), $"{target ?? "reject"}/{generation}");
                break;
            case "admit":
                Assert.Equal(B("expected"), Lifecycle.Eligible(B("identity"), B("signature"),
                    B("digest"), B("compatible"), B("ready")));
                break;
            case "call":
                Assert.Equal(B("expected"), Lifecycle.CanCall(B("issued"), B("identity"),
                    B("generation"), B("live"), B("allowed")));
                break;
            case "gate":
                Assert.Equal(S("expected"), Lifecycle.RequestGate(S("seen"), B("busy"),
                    B("revision"), B("generation")));
                break;
            case "void":
                Assert.Equal(S("expected"), Lifecycle.VoidGate(S("seen"), B("busy"),
                    B("revision"), B("generation")));
                break;
            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void AllEightDomainsHaveTheirFullExpectedSize()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(new[] { "startup", "home", "beside", "transition", "admit", "gate", "void", "call" }, counts.Keys);
        Assert.Equal(7, counts["startup"]);
        Assert.Equal(6 * 2 * 2, counts["home"]);
        Assert.Equal(3 * 6 * 2, counts["beside"]);
        Assert.Equal(5 * 10 * 3 * 2, counts["transition"]);
        Assert.Equal(1 << 5, counts["admit"]);
        Assert.Equal(1 << 5, counts["call"]);
        Assert.Equal(4 * 2 * 2 * 2, counts["gate"]);
        Assert.Equal(4 * 2 * 2 * 2, counts["void"]);
    }
}
