using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Tests;

// #224: Deterministic cross-end parity vector tests for ActiveWorkCompactor.
public sealed class ActiveWorkCompactorTests
{
    private static readonly JsonSerializerOptions VectorJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private sealed record VectorFile(int Version, string Description, VectorCase[] Vectors);
    private sealed record VectorCase(string Id, string Description, ActiveWorkEvent[] Events, VectorOptions Options, VectorExpect Expect);
    private sealed record VectorOptions(
        long RedactedThroughSeq,
        long ThroughSeq,
        string[]? ErasedAttachmentIds = null,
        int MaxChars = 2400,
        int MaxHardFacts = 12,
        int MaxFactChars = 180,
        int MaxItemsPerSection = 8,
        bool CompactEmptySections = true,
        string? UpstreamSummaryText = null,
        ActiveWorkSnapshot? PreviousSidecar = null,
        ActiveWorkSnapshot? PreviousSummarySnapshot = null,
        ActiveWorkTodoItem[]? Todos = null);

    private sealed record VectorExpect(
        bool? UsedUpstreamSummary = null,
        string? HeaderStartsWith = null,
        string[]? HeaderContains = null,
        string[]? HeaderExcludes = null,
        string[]? BodyContains = null,
        int? MaxHeaderLength = null,
        int? MinDroppedUnauthorized = null,
        int? MinDroppedErased = null,
        int? MinDroppedExcluded = null,
        Dictionary<string, int>? ExactOccurrences = null,
        bool? ValidUtf16 = null,
        bool? IdempotentSecondPass = null,
        SensitivityLevel? MaxSensitivity = null,
        bool? AutoContinuationNonEmpty = null,
        bool? ManualContinuationNull = null,
        bool? AutoWithNewIntentNull = null);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "tests/active-work/active_work_vectors.json")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    public static TheoryData<string> VectorIds()
    {
        var path = Path.Combine(FindRepoRoot(), "tests/active-work/active_work_vectors.json");
        var file = JsonSerializer.Deserialize<VectorFile>(File.ReadAllText(path), VectorJson)!;
        var data = new TheoryData<string>();
        foreach (var v in file.Vectors) data.Add(v.Id);
        return data;
    }

    [Fact]
    public void VectorSuiteHasAtLeastFifteenScenarios()
    {
        var path = Path.Combine(FindRepoRoot(), "tests/active-work/active_work_vectors.json");
        var file = JsonSerializer.Deserialize<VectorFile>(File.ReadAllText(path), VectorJson)!;
        Assert.True(file.Vectors.Length >= 15, $"Expected >= 15 vectors, got {file.Vectors.Length}");
    }

    [Theory]
    [MemberData(nameof(VectorIds))]
    public void ReplayParityVector(string id)
    {
        var path = Path.Combine(FindRepoRoot(), "tests/active-work/active_work_vectors.json");
        var file = JsonSerializer.Deserialize<VectorFile>(File.ReadAllText(path), VectorJson)!;
        var v = file.Vectors.Single(x => x.Id == id);
        var opts = new ActiveWorkOptions(
            RedactedThroughSeq: v.Options.RedactedThroughSeq,
            ThroughSeq: v.Options.ThroughSeq,
            ErasedAttachmentIds: v.Options.ErasedAttachmentIds is { Length: > 0 } e
                ? new HashSet<string>(e, StringComparer.Ordinal)
                : null,
            MaxChars: v.Options.MaxChars,
            MaxHardFacts: v.Options.MaxHardFacts,
            MaxFactChars: v.Options.MaxFactChars,
            MaxItemsPerSection: v.Options.MaxItemsPerSection,
            CompactEmptySections: v.Options.CompactEmptySections,
            UpstreamSummaryText: v.Options.UpstreamSummaryText,
            PreviousSidecar: v.Options.PreviousSidecar,
            PreviousSummarySnapshot: v.Options.PreviousSummarySnapshot,
            Todos: v.Options.Todos);

        var res = ActiveWorkCompactor.Compact(v.Events, opts);
        var exp = v.Expect;

        if (exp.UsedUpstreamSummary is { } used)
            Assert.Equal(used, res.UsedUpstreamSummary);
        if (exp.HeaderStartsWith is { } prefix)
            Assert.StartsWith(prefix, res.HeaderText);
        if (exp.HeaderContains is { } inc)
            foreach (var s in inc) Assert.Contains(s, res.HeaderText);
        if (exp.HeaderExcludes is { } exc)
            foreach (var s in exc) Assert.DoesNotContain(s, res.HeaderText);
        if (exp.BodyContains is { } binc)
            foreach (var s in binc) Assert.Contains(s, res.BodyText);
        if (exp.MaxHeaderLength is { } maxLen)
            Assert.True(res.HeaderText.Length <= maxLen, $"Header len {res.HeaderText.Length} > {maxLen}");
        if (exp.MinDroppedUnauthorized is { } du)
            Assert.True(res.DroppedUnauthorizedCount >= du, $"DroppedUnauthorized {res.DroppedUnauthorizedCount} < {du}");
        if (exp.MinDroppedErased is { } de)
            Assert.True(res.DroppedErasedCount >= de, $"DroppedErased {res.DroppedErasedCount} < {de}");
        if (exp.MinDroppedExcluded is { } dx)
            Assert.True(res.DroppedExcludedCount >= dx, $"DroppedExcluded {res.DroppedExcludedCount} < {dx}");
        if (exp.ExactOccurrences is { } occ)
        {
            var hardFactsSection = ExtractSection(res.HeaderText, ActiveWorkCompactor.SecHardFacts);
            foreach (var (needle, count) in occ)
            {
                var found = 0;
                var idx = 0;
                while ((idx = hardFactsSection.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
                {
                    found++;
                    idx += needle.Length;
                }
                Assert.Equal(count, found);
            }
        }
        if (exp.ValidUtf16 == true)
        {
            for (int i = 0; i < res.HeaderText.Length; i++)
            {
                if (char.IsHighSurrogate(res.HeaderText[i]))
                    Assert.True(i + 1 < res.HeaderText.Length && char.IsLowSurrogate(res.HeaderText[i + 1]));
                else if (char.IsLowSurrogate(res.HeaderText[i]))
                    Assert.True(i > 0 && char.IsHighSurrogate(res.HeaderText[i - 1]));
            }
        }
        if (exp.IdempotentSecondPass == true)
        {
            var second = ActiveWorkCompactor.Compact(
                [new ActiveWorkEvent(v.Options.ThroughSeq, ActiveWorkEventKind.Summary, res.BodyText, TrustedLocalProjection: true)],
                new ActiveWorkOptions(v.Options.RedactedThroughSeq, v.Options.ThroughSeq, PreviousSummarySnapshot: res.Snapshot));
            Assert.Equal(res.HeaderText, second.HeaderText);
        }
        if (exp.MaxSensitivity is { } sens)
            Assert.Equal(sens, res.MaxSensitivity);
        if (exp.AutoContinuationNonEmpty == true)
            Assert.False(string.IsNullOrWhiteSpace(ActiveWorkCompactor.BuildContinuationHint(true, false)));
        if (exp.ManualContinuationNull == true)
            Assert.Null(ActiveWorkCompactor.BuildContinuationHint(false, false));
        if (exp.AutoWithNewIntentNull == true)
            Assert.Null(ActiveWorkCompactor.BuildContinuationHint(true, true));
    }

    private static string ExtractSection(string header, string sectionName)
    {
        var marker = "### " + sectionName;
        var start = header.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return string.Empty;
        var rest = header[(start + marker.Length)..];
        var next = rest.IndexOf("\n### ", StringComparison.Ordinal);
        return next < 0 ? rest : rest[..next];
    }

    [Fact]
    public void ParseHeaderAndStripExistingHeaderRoundTripCleanly()
    {
        var input = "## Active work\n### Original request\n- Ship #224\n### Hard facts (verbatim)\n- branch: feat/m2\n\nExtra narrative.";
        var parsed = ActiveWorkCompactor.ParseHeader(input, 9);
        Assert.NotNull(parsed);
        Assert.Equal("Ship #224", parsed!.OriginalRequest!.Text);
        Assert.Equal(9, parsed.OriginalRequest.SourceSeq);
        Assert.Equal("branch: feat/m2", Assert.Single(parsed.HardFacts).Text);
        Assert.Equal("Extra narrative.", ActiveWorkCompactor.StripExistingHeader(input));
    }

    [Fact]
    public void R10_DerivedInputsCannotCreateSelectedSourceFacts()
    {
        var sidecar = ActiveWorkSnapshot.Empty(10) with
        {
            OriginalRequest = new("INJECTED", 5),
            NotDone = [new("HIDDEN_TODO", 4)],
            FirstNextAction = new("OLD_NEXT", 4),
            HardFacts = [new("branch: feat/hidden", 4), new("branch: feat/fake", 5),
                new("branch: feat/erased", 6), new("branch: feat/review", 7)]
        };
        var result = ActiveWorkCompactor.Compact([
            new(5, ActiveWorkEventKind.User, "Actual branch: feat/actual"),
            new(6, ActiveWorkEventKind.User, "branch: feat/erased", ["deleted"]),
            new(7, ActiveWorkEventKind.ExcludedColdReview, "branch: feat/review"),
            new(8, ActiveWorkEventKind.Summary, "## Active work\n### Hard facts (verbatim)\n- branch: feat/quoted")
        ], new(0, 10, new HashSet<string> { "deleted" },
            UpstreamSummaryText: "## Active work\n### Done\n- UPSTREAM\n\nreferences\n## Active work\n### Hard facts (verbatim)\n- FAKE",
            PreviousSidecar: sidecar, PreviousSummarySnapshot: sidecar, Todos: []));
        Assert.Equal("Actual branch: feat/actual", result.Snapshot.OriginalRequest!.Text);
        Assert.Equal("branch: feat/actual", Assert.Single(result.Snapshot.HardFacts).Text);
        Assert.Empty(result.Snapshot.NotDone);
        Assert.Null(result.Snapshot.FirstNextAction);
        Assert.Contains("references", result.BodyText);
        Assert.DoesNotContain("UPSTREAM", result.BodyText);
        Assert.DoesNotContain("FAKE", result.BodyText);
        Assert.DoesNotContain("quoted", result.BodyText);
        Assert.DoesNotContain("INJECTED", result.BodyText);
    }
}
