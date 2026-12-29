using Formal.Vectors;
using Longe.Agent;
using Longe.Shiye.Worker;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>M15 #339 Part 1, M15-14, Shiye R-17 / R-18.
/// Exhaustive replay of <c>Formal.ManuscriptProvenance</c> against the real C# implementations
/// (<c>Longe.Shiye.Worker.ManuscriptProvenance</c> and <c>Longe.Agent.ResourceWritePolicy.MergeVolumeDiffCard</c>).</summary>
public sealed class ManuscriptProvenanceFormalVectorTests
{
    private const string FileName = "manuscript-provenance-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static ProvenanceDiffDecision ParseDecision(string text) => text switch
    {
        "pending" => ProvenanceDiffDecision.Pending,
        "accepted" => ProvenanceDiffDecision.Accepted,
        "rejected" => ProvenanceDiffDecision.Rejected,
        "voided" => ProvenanceDiffDecision.Voided,
        "outcome_unknown" => ProvenanceDiffDecision.OutcomeUnknown,
        _ => throw new InvalidOperationException(text)
    };

    private static string FormatMergeCard(ResourceWriteMergeCardVerdict v) => v switch
    {
        ResourceWriteMergeCardVerdict.MergeIntoExistingCard => "merge_into_existing_card",
        ResourceWriteMergeCardVerdict.CreateNewCard => "create_new_card",
        ResourceWriteMergeCardVerdict.DenySizeLimit => "deny_size_limit",
        _ => throw new InvalidOperationException(v.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "merge":
            {
                var actual = ManuscriptProvenance.Merge(
                    ManuscriptProvenance.Parse(v.GetString("a")),
                    ManuscriptProvenance.Parse(v.GetString("b")));
                Assert.Equal(v.GetString("expected"), ManuscriptProvenance.Format(actual));
                break;
            }
            case "split":
            {
                var (left, right) = ManuscriptProvenance.Split(ManuscriptProvenance.Parse(v.GetString("provenance")));
                var expected = v.Expected.EnumerateArray().Select(e => e.GetString()!).ToArray();
                Assert.Equal<string[]>(expected, [ManuscriptProvenance.Format(left), ManuscriptProvenance.Format(right)]);
                break;
            }
            case "onUserEdit":
            {
                var actual = ManuscriptProvenance.OnUserEdit(
                    ManuscriptProvenance.Parse(v.GetString("provenance")),
                    v.GetBoolean("changed"));
                Assert.Equal(v.GetString("expected"), ManuscriptProvenance.Format(actual));
                break;
            }
            case "onUserNew":
            {
                var actual = ManuscriptProvenance.OnUserNew(v.GetBoolean("isPaste"));
                Assert.Equal(v.GetString("expected"), ManuscriptProvenance.Format(actual));
                break;
            }
            case "onUserPasteInto":
            {
                var actual = ManuscriptProvenance.OnUserPasteInto(
                    ManuscriptProvenance.Parse(v.GetString("provenance")),
                    v.GetBoolean("nonEmpty"));
                Assert.Equal(v.GetString("expected"), ManuscriptProvenance.Format(actual));
                break;
            }
            case "onModelInsert":
            {
                var actual = ManuscriptProvenance.OnModelInsert(ParseDecision(v.GetString("decision")));
                if (v.Expected.ValueKind == System.Text.Json.JsonValueKind.Null)
                    Assert.Null(actual);
                else
                    Assert.Equal(v.Expected.GetString(), ManuscriptProvenance.Format(actual!.Value));
                break;
            }
            case "onModelEdit":
            {
                var (nextProv, mutated) = ManuscriptProvenance.OnModelEdit(
                    ManuscriptProvenance.Parse(v.GetString("provenance")),
                    ParseDecision(v.GetString("decision")),
                    v.GetBoolean("changed"));
                Assert.Equal(v.Expected.GetProperty("provenance").GetString(), ManuscriptProvenance.Format(nextProv));
                Assert.Equal(v.Expected.GetProperty("mutated").GetBoolean(), mutated);
                break;
            }
            case "hasModelInvolvement":
            {
                Assert.Equal(v.GetBoolean("expected"),
                    ManuscriptProvenance.HasModelInvolvement(ManuscriptProvenance.Parse(v.GetString("provenance"))));
                break;
            }
            case "mergeVolumeDiffCard":
            {
                var actual = ResourceWritePolicy.MergeVolumeDiffCard(
                    v.GetBoolean("sameTurn"),
                    v.GetBoolean("sameContainer"),
                    v.GetBoolean("sameItem"),
                    v.GetBoolean("existingPending"),
                    v.GetBoolean("baseDigestMatches"),
                    v.GetBoolean("mergedWithinSize"));
                Assert.Equal(v.GetString("expected"), FormatMergeCard(actual));
                break;
            }
            default:
                throw new InvalidOperationException(op);
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(
            ["hasModelInvolvement", "merge", "mergeVolumeDiffCard", "onModelEdit", "onModelInsert", "onUserEdit", "onUserNew", "onUserPasteInto", "split"],
            counts.Keys.Order());
        Assert.Equal(9, counts["merge"]);
        Assert.Equal(3, counts["split"]);
        Assert.Equal(6, counts["onUserEdit"]);
        Assert.Equal(2, counts["onUserNew"]);
        Assert.Equal(6, counts["onUserPasteInto"]);
        Assert.Equal(5, counts["onModelInsert"]);
        Assert.Equal(30, counts["onModelEdit"]);
        Assert.Equal(3, counts["hasModelInvolvement"]);
        Assert.Equal(64, counts["mergeVolumeDiffCard"]);
        Assert.Equal(128, counts.Values.Sum());
    }

    private static string Reconciled(string newBody, params (string Id, string Text, string From)[] old)
    {
        var next = 0;
        var rows = ManuscriptProvenance.ReconcileAcceptedModelBody(
            [.. old.Select(o => new ParagraphState(o.Id, o.Text,
                ManuscriptProvenance.TryParse(o.From, out var p) ? p : throw new InvalidOperationException(o.From)))],
            newBody, () => "n" + ++next);
        Assert.Equal(newBody, ManuscriptProvenance.JoinCanonical(rows.Select(r => r.Text)));
        return string.Join(' ', rows.Select(r => r.Id + ":" + ManuscriptProvenance.Format(r.Provenance)));
    }

    /// <summary>Which paragraph an accepted model text continues. Not formalized: Lean covers how marks evolve, not
    /// how two texts are lined up.</summary>
    [Fact]
    public void AnAcceptedTextIsLinedUpWithTheParagraphsItRewrites()
    {
        const string spring = "春山多胜事，赏玩夜忘归。", water = "掬水月在手，弄花香满衣。";
        (string, string, string)[] two = [("a", spring, "human"), ("b", water, "human")];
        // A new paragraph in front of an edited one is the model's; the edited one stays the user's own, edited.
        Assert.Equal("n1:model a:model_edited b:human", Reconciled("模型新写的开篇。\n\n春山多胜事，赏玩不知归。\n\n" + water, two));
        Assert.Equal("a:model_edited n1:model b:model_edited",
            Reconciled("春山多胜事，赏玩不知归。\n\n中间新添一段话。\n\n掬水月在手，弄花香满身。", two));
        // Rewritten beyond recognition: never the model's alone, never the user's.
        Assert.Equal("a:model_edited", Reconciled("完全不同的内容。", ("a", spring, "human")));
        Assert.Equal("a:model_edited", Reconciled("合成一段。", two));
        Assert.Equal("a:model", Reconciled("另写。", ("a", spring, "model")));
        // Text filling an empty paragraph is new text.
        Assert.Equal("n1:model", Reconciled("模型写的正文。", ("a", "", "human")));
        Assert.Equal("a:human n1:model", Reconciled(spring + "\n\n模型写的正文。", ("a", spring, "human"), ("b", "", "human")));
        Assert.Equal("", Reconciled("", two));
    }
}
