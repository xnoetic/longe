using System.Text.Json;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>Check the independent acceptance inputs, not a second translation of Lean.</summary>
public class SemanticExamples
{
    internal static JsonElement Spec(string file)
    {
        using var input = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "specs", file)));
        return input.RootElement.Clone();
    }

    private static readonly JsonElement Examples = Spec("cases.json");
    private static readonly JsonElement Table = Spec("lifecycle.json");

    public static IEnumerable<object[]> Startups() =>
        Examples.GetProperty("startup").EnumerateArray().Select(row => new object[]
        {
            row.GetProperty("id").GetString()!, row.GetProperty("record").GetString()!,
            row.GetProperty("view").GetString()!, row.GetProperty("automaticInstalls").GetInt32()
        });

    [Theory]
    [MemberData(nameof(Startups))]
    public void A1ToA7(string id, string record, string view, int automaticInstalls)
    {
        Assert.StartsWith("A-", id);
        Assert.Equal(view, Lifecycle.Startup(record));
        Assert.Equal(automaticInstalls, Lifecycle.Transition(record, "bootstrap", "host", true) == null ? 0 : 1);
    }

    public static IEnumerable<object[]> Transitions() =>
        Examples.GetProperty("transitions").EnumerateArray().Select(row => new object[]
        {
            row[0].GetString()!, row[1].GetString()!, row[2].GetString()!, row[3].GetString()!,
            row[4].GetString()!, row[5].GetString()!, row[6].GetInt32()
        });

    [Theory]
    [MemberData(nameof(Transitions))]
    public void A8ToA26(string id, string state, string action, string actor, string proof, string expected, int newGenerations)
    {
        Assert.StartsWith("A-", id);
        Assert.Contains(proof, new[] { "pass", "fail" });
        var actual = Lifecycle.Transition(state, action, actor, proof == "pass");
        Assert.Equal(expected, actual ?? "reject");
        Assert.Equal(8L + newGenerations, Lifecycle.Advance(8, actual, proof == "pass"));
    }

    [Fact]
    public void R1ThroughR3_AllPermittedAndUnlistedCombinations()
    {
        var states = Table.GetProperty("startupView").EnumerateObject().Select(v => v.Name).ToArray();
        var rules = Table.GetProperty("transitions").EnumerateArray().ToArray();
        var actions = rules.Select(row => row.GetProperty("action").GetString()!).Append("bootstrap").Distinct().ToArray();
        Assert.Equal((5, 11, 10), (states.Length, rules.Length, actions.Length));
        Assert.Equal("reject", Table.GetProperty("default").GetString());
        var evaluated = 0;
        foreach (var s in states)
        foreach (var a in actions)
        foreach (var actor in new[] { "user", "host", "agent" })
        foreach (var ok in new[] { false, true })
        {
            var match = rules.SingleOrDefault(row => row.GetProperty("from").GetString() == s
                && row.GetProperty("action").GetString() == a && row.GetProperty("actor").GetString() == actor);
            var expected = match.ValueKind == JsonValueKind.Undefined ? null :
                match.GetProperty(ok ? "pass" : "fail").GetString();
            Assert.Equal(expected, Lifecycle.Transition(s, a, actor, ok));
            evaluated++;
        }
        Assert.Equal(300, evaluated);
    }

    [Fact]
    public void UnknownInputIsNeverFreshOrAuthorized()
    {
        Assert.Equal("diagnostics", Lifecycle.Startup(null));
        Assert.Null(Lifecycle.Transition("ACTIVE","uninstall","user",true));
        Assert.Null(Lifecycle.Transition("removed","reinstall","store",true));
        Assert.Null(Lifecycle.Transition("active","overwrite","user",true));
        Assert.Null(Lifecycle.Transition("disabled","replace","user",true));
        Assert.Equal("reject", Lifecycle.RequestGate("unrecognized",false,true,true));
        Assert.Throws<ArgumentOutOfRangeException>(() => Lifecycle.Advance(-1,"active",true));
        Assert.Throws<OverflowException>(() => Lifecycle.Advance(long.MaxValue,"active",true));
    }
}
