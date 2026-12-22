using Formal.Vectors;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>
/// Worker R-7, R-3, R-12, D-88, D-90 Q3/Q4 (#184, #189). Exhaustive replay of all 221 Lean vectors in
/// <c>worker-taint-vectors.json</c> against <see cref="WorkerTaintPolicy"/>.
/// </summary>
public sealed class WorkerTaintFormalVectorTests
{
    private const string FileName = "worker-taint-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static SensitivityLevel ParseLevel(string text) => text switch
    {
        "l0_public" => SensitivityLevel.Public,
        "l1_internal" => SensitivityLevel.Internal,
        "l2_confidential" => SensitivityLevel.Confidential,
        "l3_secret" => SensitivityLevel.Secret,
        _ => throw new InvalidOperationException($"Unknown sensitivity level: {text}")
    };

    private static SensitivityLevel? ParseNullableLevel(string? text) =>
        text is null ? null : ParseLevel(text);

    private static string FormatLevel(SensitivityLevel level) => level switch
    {
        SensitivityLevel.Public => "l0_public",
        SensitivityLevel.Internal => "l1_internal",
        SensitivityLevel.Confidential => "l2_confidential",
        SensitivityLevel.Secret => "l3_secret",
        _ => throw new InvalidOperationException(level.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "classify_tool":
                var classified = WorkerTaintPolicy.ClassifyToolOutput(
                    ParseLevel(v.GetString("declaredDefault")),
                    ParseNullableLevel(v.GetNullableString("runtimeTag")),
                    v.GetBoolean("tagValid"));
                Assert.Equal(v.GetString("expected"), FormatLevel(classified));

                // Tools send a string: both callers of the shared parser must agree with the model on it.
                var declared = ParseLevel(v.GetString("declaredDefault"));
                var rawTag = !v.GetBoolean("tagValid")
                    ? "not-a-level"
                    : ParseNullableLevel(v.GetNullableString("runtimeTag"))?.ToString().ToLowerInvariant();
                Assert.Equal(classified, WorkerTaintPolicy.ClassifyRawToolOutputTag(declared, rawTag));
                Assert.Equal(classified, SensitivityPolicy.ParseFailClosed(rawTag, declared));
                break;

            case "session_ingest":
                var ingested = WorkerTaintPolicy.SessionIngest(
                    ParseLevel(v.GetString("currentLevel")),
                    ParseLevel(v.GetString("incomingLevel")));
                Assert.Equal(v.GetString("expected"), FormatLevel(ingested));
                break;

            case "turn_start":
                var turnLevel = WorkerTaintPolicy.TurnStartLevel(
                    ParseLevel(v.GetString("sessionLevel")),
                    ParseLevel(v.GetString("maxInjectedMemoryLevel")),
                    ParseLevel(v.GetString("maxAttachmentLevel")));
                Assert.Equal(v.GetString("expected"), FormatLevel(turnLevel));
                break;

            case "memory_filter":
                var injectable = WorkerTaintPolicy.IsMemoryInjectable(
                    ParseLevel(v.GetString("memLevel")),
                    ParseLevel(v.GetString("targetModelMaxLevel")));
                Assert.Equal(v.GetBoolean("expected"), injectable);
                break;

            case "alias_level":
                var sourceLevels = v.Get("sourceLevels")
                    .EnumerateArray()
                    .Select(e => ParseLevel(e.GetString()!))
                    .ToArray();
                var effective = WorkerTaintPolicy.ComputeAliasEffectiveLevel(sourceLevels);
                var expectedStr = v.GetNullableString("expected");
                Assert.Equal(expectedStr, effective.HasValue ? FormatLevel(effective.Value) : null);
                break;

            case "egress":
                var allowed = WorkerTaintPolicy.CanEgress(
                    ParseLevel(v.GetString("turnLevel")),
                    ParseLevel(v.GetString("actualSourceMaxLevel")),
                    v.GetBoolean("isExternalPersonalMcp"));
                Assert.Equal(v.GetBoolean("expected"), allowed);
                break;

            case "cold_review":
                var canReview = WorkerTaintPolicy.CanColdReview(
                    ParseLevel(v.GetString("sessionLevel")),
                    ParseLevel(v.GetString("reviewModelMaxLevel")));
                Assert.Equal(v.GetBoolean("expected"), canReview);
                break;

            default:
                throw new InvalidOperationException($"Unknown worker-taint op: {op}");
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var all = FormalVectors.All(FileName);
        Assert.Equal(221, all.Count);
        var counts = all.GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(
            ["alias_level", "classify_tool", "cold_review", "egress", "memory_filter", "session_ingest", "turn_start"],
            counts.Keys.Order());
        Assert.Equal(40, counts["classify_tool"]);
        Assert.Equal(16, counts["session_ingest"]);
        Assert.Equal(64, counts["turn_start"]);
        Assert.Equal(16, counts["memory_filter"]);
        Assert.Equal(37, counts["alias_level"]);
        Assert.Equal(32, counts["egress"]);
        Assert.Equal(16, counts["cold_review"]);
        Assert.Equal(4, Enum.GetValues<SensitivityLevel>().Length);
        Assert.Equal(all.Count, all.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
