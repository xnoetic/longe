using System.Text.Json;
using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

// Workbench R-3, R-12 · W08. The attempt end labels, partial-text retention and the journal
// checker, each over its whole input domain. The driver's traces are proven in Formal.Harness;
// the integration tests check real journals with the same Decisions.Follow.
public sealed class HarnessFormalVectorTests
{
    private const string FileName = "harness-vectors.json";
    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string Name<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static T Parse<T>(string text) where T : struct, Enum =>
        Enum.GetValues<T>().Single(value => Name(value) == text);

    private static AttemptRecord Record(string text)
    {
        if (text == "intent") return new(AttemptRecordKind.Intent);
        var parts = text.Split(':');
        return parts[0] switch
        {
            "close" => new(AttemptRecordKind.Close, Close: Parse<AttemptClose>(parts[1])),
            "phase" => new(AttemptRecordKind.Phase, Phase: Parse<JobState>(parts[1])),
            _ => throw new InvalidDataException("Unknown record: " + text),
        };
    }

    private static string Track(AttemptTrack? track) => track is { } t
        ? (t.Live ? "true" : "false") + "/" + Name(t.Phase) : "denied";

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        object actual = op switch
        {
            "abandon" => Name(Decisions.Abandon(v.GetBoolean("sent"), v.GetBoolean("definite"), v.GetBoolean("cancelled"))),
            "keepsText" => Decisions.KeepsText(Parse<AttemptClose>(v.GetString("close")), v.GetBoolean("guarded")),
            "follow" => Track(Decisions.Follow(new AttemptTrack(v.GetBoolean("live"), Parse<JobState>(v.GetString("phase"))),
                Record(v.GetString("record")))),
            _ => throw new InvalidDataException("Unknown harness operation: " + op),
        };
        if (actual is bool flag) Assert.Equal(v.Expected.GetBoolean(), flag);
        else Assert.Equal(v.GetString("expected"), actual);
    }

    [Fact]
    public void EntireDomainsAreReplayed()
    {
        var cases = FormalVectors.All(FileName);
        Assert.Equal(288, cases.Count);
        Assert.Equal(8, cases.Count(v => v.Op == "abandon"));
        Assert.Equal(10, cases.Count(v => v.Op == "keepsText"));
        Assert.Equal(270, cases.Count(v => v.Op == "follow"));
        Assert.Equal(5, Enum.GetValues<AttemptClose>().Length);
        Assert.Equal(3, Enum.GetValues<AttemptRecordKind>().Length);
        Assert.Equal(9, Enum.GetValues<JobState>().Length);
        Assert.Equal(cases.Count, cases.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}