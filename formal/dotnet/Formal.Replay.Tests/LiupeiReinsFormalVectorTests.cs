using System.Text.Json;
using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

// Workbench R-34, R-36 §6, R-40, R-41, R-42 §2, R-43 (D-46, D-47, D-58). Replays Formal.LiupeiReins
// against the real Longe.Agent.LiupeiReins, one vector at a time.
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
    private static string Json(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static LiupeiReinsReading ReinsOf(string bits) =>
        bits.Length == 6 && bits.All(c => c is '0' or '1')
            ? new(bits[0] == '1', bits[1] == '1', bits[2] == '1', bits[3] == '1', bits[4] == '1', bits[5] == '1')
            : throw new InvalidDataException("Bad reins: " + bits);

    private static string BitsOf(LiupeiReinsReading r) =>
        string.Concat(new[] { r.Time, r.Position, r.Human, r.Momentum, r.Change, r.Verify }.Select(b => b ? '1' : '0'));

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

    private static LiupeiCaseState CaseOf(FormalVector v) => new(
        v.GetBoolean("crossSectionStale"), v.GetBoolean("covenantLocked"), v.GetBoolean("verifiedCandidate"),
        v.GetBoolean("budgetForOneVerification"), v.GetBoolean("planMode"), v.GetBoolean("writableTargetLocked"),
        v.GetBoolean("rollbackIssued"), v.GetBoolean("cardPending"), v.GetBoolean("questionPending"),
        v.GetBoolean("awaitingApproval"), v.GetBoolean("kernelAbstained"), v.GetBoolean("legislationHold"),
        v.GetBoolean("explanationsUnseparated"), v.GetBoolean("unknownOutcome"), v.GetBoolean("reframeExhausted"));

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        var actual = op switch
        {
            "triage" => Json(Camel(LiupeiReins.Triage(
                v.GetBoolean("nonEntryTopic"), v.GetBoolean("sealedTable"), v.GetBoolean("decided")))),
            "kernelMayRun" => Json(LiupeiReins.KernelMayRun(
                Parse<LiupeiTriage>(v.GetString("triage")), v.GetBoolean("covenantLocked"))),
            "cellOf" => Json(LiupeiReins.CellOf(Parse<LiupeiTool>(v.GetString("tool")), v.GetBoolean("targetInCovenant"))
                is { } cell ? Camel(cell) : null),
            "cellOpen" => Json(LiupeiReins.CellOpen(Parse<LiupeiCell>(v.GetString("cell")), ReinsOf(v.GetString("reins")),
                v.GetBoolean("lookReady"), v.GetBoolean("budgetOk"))),
            "offered" => Json(LiupeiReins.Offered(Parse<LiupeiTool>(v.GetString("tool")), v.GetBoolean("targetInCovenant"),
                ReinsOf(v.GetString("reins")), v.GetBoolean("lookReady"), v.GetBoolean("budgetOk"))),
            "read" => Json(BitsOf(LiupeiReins.Read(CaseOf(v)))),
            "covenantStep" => Json(LiupeiReins.CovenantStep(
                Parse<LiupeiCovenant>(v.GetString("state")), Parse<LiupeiCovenantEvent>(v.GetString("event")))
                is { } c ? Camel(c) : null),
            "passStillValid" => Json(LiupeiReins.PassStillValid(v.GetInt32("passedCovenant"), v.GetInt32("passedTestSet"),
                v.GetInt32("currentCovenant"), v.GetInt32("currentTestSet"))),
            "promote" => LiupeiReins.Promote(Relations[v.GetString("relation")], EventOf(v)) is { } promoted
                ? Json(RelationLabel(promoted)) : "null",
            "entersFactZone" => Json(LiupeiReins.EntersFactZone(Parse<LiupeiEntryKind>(v.GetString("kind")),
                v.GetBoolean("authoritative"))),
            "reserve" => Json(LiupeiReins.Reserve(v.GetInt32("cap"))),
            "probeAllowed" => Json(LiupeiReins.ProbeAllowed(v.GetInt32("cap"), v.GetInt32("usedExplore"),
                v.GetInt32("usedVerify"))),
            "badge" => Json(Camel(LiupeiReins.Badge(v.GetBoolean("landedReceipt"), v.GetBoolean("userStopped"),
                v.GetBoolean("verifiedUnlanded"), v.GetBoolean("candidateUnverified")))),
            "independentSources" => Json(LiupeiReins.IndependentSources(v.Get("origins").EnumerateArray()
                .Select(o => o.ValueKind == JsonValueKind.Null ? null : "origin-" + o.GetInt32()))),
            "stillCurrent" => Json(LiupeiReins.StillCurrent("digest-" + v.GetInt32("readDigest"),
                "digest-" + v.GetInt32("nowDigest"))),
            _ => throw new InvalidDataException("Unknown liupei reins operation: " + op),
        };
        Assert.Equal(v.Expected.GetRawText(), actual);
    }

    [Fact]
    public void EntireDomainsAreReplayed()
    {
        var cases = FormalVectors.All(FileName);
        Assert.Equal(1422, cases.Count);
        Assert.Equal(8, cases.Count(v => v.Op == "triage"));
        Assert.Equal(8, cases.Count(v => v.Op == "kernelMayRun"));
        Assert.Equal(2 * Enum.GetValues<LiupeiTool>().Length, cases.Count(v => v.Op == "cellOf"));
        Assert.Equal(560, cases.Count(v => v.Op == "cellOpen"));
        Assert.Equal(312, cases.Count(v => v.Op == "offered"));
        Assert.Equal(108, cases.Count(v => v.Op == "read"));
        Assert.Equal(16, cases.Count(v => v.Op == "covenantStep"));
        Assert.Equal(81, cases.Count(v => v.Op == "passStillValid"));
        Assert.Equal(Relations.Count * 13, cases.Count(v => v.Op == "promote"));
        Assert.Equal(2 * Enum.GetValues<LiupeiEntryKind>().Length, cases.Count(v => v.Op == "entersFactZone"));
        Assert.Equal(16, cases.Count(v => v.Op == "badge"));
        Assert.Equal(4, Enum.GetValues<LiupeiTriage>().Length);
        Assert.Equal(8, Enum.GetValues<LiupeiCell>().Length);
        Assert.Equal(4, Enum.GetValues<LiupeiCovenant>().Length);
        Assert.Equal(4, Enum.GetValues<LiupeiCovenantEvent>().Length);
        Assert.Equal(6, Enum.GetValues<LiupeiRelation>().Length);
        Assert.Equal(5, Enum.GetValues<LiupeiBadge>().Length);
        Assert.Equal(cases.Count, cases.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
