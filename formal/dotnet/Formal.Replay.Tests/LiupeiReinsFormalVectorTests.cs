using System.Text.Json;
using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

// D-58, D-94, D-98 (step 3 cleanup). Replays the retained enterprise/attached-table Formal.LiupeiReins
// model (seven-topic triage and relation promotion gate) against Longe.Agent.LiupeiReins.
public sealed class LiupeiReinsFormalVectorTests
{
    private const string FileName = "liupei-reins-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string Camel<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static T Parse<T>(string label) where T : struct, Enum =>
        Enum.GetValues<T>().Single(value => Camel(value) == label);

    private static string Json(string? label) => label == null ? "null" : JsonSerializer.Serialize(label);
    private static string Json(bool value) => value ? "true" : "false";

    private static readonly Dictionary<string, LiupeiRelation> Relations = new()
    {
        ["hypothesis"] = LiupeiRelation.Hypothesis,
        ["hypothesisColdReadUsed"] = LiupeiRelation.HypothesisColdReadUsed,
        ["fact-measured"] = LiupeiRelation.FactMeasured,
        ["fact-human"] = LiupeiRelation.FactHuman,
        ["fact-coldRead"] = LiupeiRelation.FactColdRead,
        ["refuted"] = LiupeiRelation.Refuted,
    };

    private static string RelationLabel(LiupeiRelation rel) => Relations.Single(p => p.Value == rel).Key;

    private static LiupeiPromotionEvent EventOf(FormalVector v) => v.GetString("event") switch
    {
        "measure" => new(LiupeiPromotionKind.Measure, ExpectationFirst: v.GetBoolean("expectationFirst"), Hit: v.GetBoolean("hit")),
        "confirm" => new(LiupeiPromotionKind.Confirm, Yes: v.GetBoolean("yes")),
        "coldRead" => new(LiupeiPromotionKind.ColdRead, ByDrafter: v.GetBoolean("byDrafter"),
            Answer: Parse<LiupeiColdAnswer>(v.GetString("answer"))),
        "resubmitVerbatim" => new(LiupeiPromotionKind.ResubmitVerbatim),
        var e => throw new InvalidDataException("Unknown promotion event: " + e),
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        var actual = op switch
        {
            "triage" => Json(Camel(LiupeiReins.Triage(
                v.GetBoolean("nonEntryTopic"), v.GetBoolean("hasTable")))),
            "kernelMayRun" => Json(LiupeiReins.KernelMayRun(
                Parse<LiupeiTriage>(v.GetString("triage")))),
            "promote" => LiupeiReins.Promote(Relations[v.GetString("relation")], EventOf(v)) is { } promoted
                ? Json(RelationLabel(promoted)) : "null",
            _ => throw new InvalidDataException("Unknown liupei reins operation: " + op),
        };
        Assert.Equal(v.Expected.GetRawText(), actual);
    }

    [Fact]
    public void EntireDomainsAreReplayed()
    {
        var cases = FormalVectors.All(FileName);
        Assert.Equal(85, cases.Count);
        Assert.Equal(4, cases.Count(v => v.Op == "triage"));
        Assert.Equal(3, cases.Count(v => v.Op == "kernelMayRun"));
        Assert.Equal(Relations.Count * 13, cases.Count(v => v.Op == "promote"));
        Assert.Equal(3, Enum.GetValues<LiupeiTriage>().Length);
        Assert.Equal(6, Enum.GetValues<LiupeiRelation>().Length);
        Assert.Equal(cases.Count, cases.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
