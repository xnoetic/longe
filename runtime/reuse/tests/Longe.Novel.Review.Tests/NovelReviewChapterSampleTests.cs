using System.Security.Cryptography;
using System.Text;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// 单章审校样本（#1122 / #1121）：合成的第一章正文 + 钉住的创作契约 r2，
/// 用一份**合成的单章审校应答**回放，断言 4 处章内硬伤与文风发现都被采纳。
/// </summary>
/// <remarks>
/// <para>
/// 素材（`Fixtures/review-sample/`）：第一章 <c>body</c> 块正文 `chapter-0001.r2.txt`、
/// 契约 r2 `creative-contract.r2.md`、应答
/// <c>review-response-chapter-0001.r2.json</c>（只有模型应当输出的 JSON 数组）。
/// 三者都是手写的合成样例，模仿早先一次真实试跑里见过的应答形态。
/// </para>
/// <para>
/// 那次试跑暴露了接受面的一个缺口：模型把相邻两段拼成一句（丢掉段落之间的空行）时，
/// 精确 ordinal 定位失败、整条发现被 <c>invalid-evidence:quote-mismatch</c> 误拒，
/// 一条 major 的章内矛盾就是这样丢的。现在引文定位先精确、再按空白不敏感重试，
/// 区间映射回原文，`QuoteHash` 对原文切片求哈希。样例里相框朝向那条复现了这种引文。
/// </para>
/// </remarks>
public sealed class NovelReviewChapterSampleTests : IAsyncLifetime
{
    private const string ChapterId = "chapter-0001";
    private const string ContractId = "creative-contract";

    private ReviewFixture _fixture = null!;
    private ReviewScriptedModel _model = null!;
    private string _bookId = string.Empty;
    private string _chapterText = string.Empty;

    private NovelCaller Caller => _fixture.Caller;

    public async Task InitializeAsync()
    {
        _fixture = await ReviewFixture.CreateAsync();
        _model = new ReviewScriptedModel();
        _chapterText = ReviewSampleFixture.Chapter(ChapterId, 2);

        var book = await _fixture.Store.CreateBookAsync(
            new NovelCreateBookRequest("open-sample-1122", "雪落长街"), _fixture.Scope, _fixture.Author);
        _bookId = book.BookId;
        // 样例里第一章是 r2：先落一版草稿再改成成稿，让修订号与样例一致。
        await _fixture.WriteChapterAsync(_bookId, ChapterId, "第一章（试写）", "初稿：只写了两句。", "sample-ch1-r1");
        await _fixture.WriteChapterAsync(_bookId, ChapterId, "第一章（试写）", _chapterText, "sample-ch1-r2");
        // 契约 r2 钉成作者意图基线（审校报告引用的作者基线）。
        await _fixture.PinContractAsync(
            _bookId, ContractId, "契约草稿：条款待定。", ReviewSampleFixture.ContractR2);
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private async Task<ReviewReport> ReviewSampleAsync(string requestId)
    {
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var service = new NovelReviewService(
            _fixture.Store,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "review"));
        return await service.ReviewAsync(
            requestId,
            Caller,
            new ReviewRequest(
                snapshot,
                [ChapterId],
                [],
                // 批次审校的类别：默认三类 + 文风。
                [.. ReviewCheckKinds.Default, ReviewCheckKinds.Style],
                MaxModelCalls: 1));
    }

    private static string HashText(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>确定性文风检查产出的两条（口头禅频次、对白回声）；其余 style 发现来自模型。</summary>
    private static bool IsDeterministicStyle(Finding finding)
        => finding.Explanation.Contains("「了一下」在本章出现", StringComparison.Ordinal) ||
            finding.Explanation.Contains("对白像回声", StringComparison.Ordinal);

    [Fact]
    public async Task ReviewSample_ChapterOne_AdoptsAllFourDefectsFromTheSampleResponse()
    {
        _model.Reply(ReviewSampleFixture.ChapterOneResponse);

        var report = await ReviewSampleAsync("review-sample-ch1");

        // 提示词里既有章内一致性判据也有文风判据，正文逐字进入用户提示。
        var call = Assert.Single(_model.Calls);
        Assert.Contains("同一人物的外观", call.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("象征是否被直接点破", call.SystemPrompt, StringComparison.Ordinal);
        // 补修加的那句：不要把相邻段落拼成一句。
        Assert.Contains("不要把相邻段落拼成一句话", call.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("苏禾穿一件旧的橙色雨衣", call.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("创作契约", call.UserPrompt, StringComparison.Ordinal);

        // 4 处章内硬伤都以 verifiable-conflict / major 被采纳。
        foreach (var needle in new[] { "雨衣颜色", "相框朝向", "动作顺序", "视角矛盾" })
        {
            var finding = Assert.Single(
                report.Findings,
                candidate => candidate.Explanation.Contains(needle, StringComparison.Ordinal));
            Assert.Equal(FindingKind.VerifiableConflict, finding.Kind);
            Assert.Equal(FindingSeverity.Major, finding.Severity);
        }

        // 「那张字条」的悬空指代以 needs-confirmation 被采纳。
        var dangling = Assert.Single(
            report.Findings,
            candidate => candidate.Explanation.Contains("那张字条", StringComparison.Ordinal));
        Assert.Equal(FindingKind.NeedsConfirmation, dangling.Kind);

        // 样例应答里的 9 条发现一条都不该被拒。
        Assert.Empty(report.EffectiveRejectedFindings);
        Assert.Empty(report.UnknownAreas);
        Assert.True(report.CoverageComplete, report.Coverage);
        Assert.Contains(ReviewCheckKinds.Semantic, report.EffectiveCheckedKinds);
        Assert.Contains(ReviewCheckKinds.Style, report.EffectiveCheckedKinds);
        Assert.Equal(1, report.ModelCalls);
    }

    [Fact]
    public async Task ReviewSample_ChapterOne_StyleSuggestionsCarryLocatableQuotes()
    {
        _model.Reply(ReviewSampleFixture.ChapterOneResponse);

        var report = await ReviewSampleAsync("review-sample-ch1-style");

        // 确定性文风发现（口头禅 8 次、对白回声）仍然存在。
        var tic = Assert.Single(
            report.Findings,
            finding => finding.Explanation.Contains("「了一下」在本章出现", StringComparison.Ordinal));
        Assert.Contains("8 次", tic.Explanation, StringComparison.Ordinal);
        Assert.Single(
            report.Findings,
            finding => finding.Explanation.Contains("对白像回声", StringComparison.Ordinal));

        // 模型给的文风建议每一条都带可定位引文（Span + QuoteHash 都记下来了）。
        var modelStyle = report.Findings
            .Where(finding => finding.Kind == FindingKind.StyleSuggestion && !IsDeterministicStyle(finding))
            .ToList();
        Assert.NotEmpty(modelStyle);
        Assert.All(
            modelStyle.SelectMany(finding => finding.Evidence),
            reference =>
            {
                Assert.NotNull(reference.Span);
                Assert.NotNull(reference.QuoteHash);
            });

        // 文风建议一律不是硬冲突。
        Assert.DoesNotContain(
            report.Findings,
            finding => finding.Kind == FindingKind.StyleSuggestion &&
                finding.Severity is FindingSeverity.Critical);
    }

    [Fact]
    public async Task ReviewSample_ChapterOne_CrossParagraphQuoteIsLocatedWithOriginalSliceHash()
    {
        _model.Reply(ReviewSampleFixture.ChapterOneResponse);

        var report = await ReviewSampleAsync("review-sample-ch1-span");

        // 相框朝向那条的第二句引文跨了两段：区间必须指回原文（切片含空行），哈希按切片算。
        var frame = Assert.Single(
            report.Findings,
            finding => finding.Explanation.Contains("相框朝向", StringComparison.Ordinal));
        var crossParagraph = frame.Evidence
            .Select(reference => (reference, slice: _chapterText.Substring(
                reference.Span!.Start, reference.Span.Length)))
            .Single(entry => entry.slice.Contains("\n\n", StringComparison.Ordinal));
        Assert.Equal(HashText(crossParagraph.slice), crossParagraph.reference.QuoteHash);

        // 精确命中的证据：QuoteHash 等于 quote 本身的哈希（引用与切片一致）。
        var raincoat = Assert.Single(
            report.Findings,
            finding => finding.Explanation.Contains("雨衣颜色", StringComparison.Ordinal));
        var exact = raincoat.Evidence[0];
        var exactSlice = _chapterText.Substring(exact.Span!.Start, exact.Span.Length);
        Assert.Equal(HashText(exactSlice), exact.QuoteHash);
        Assert.DoesNotContain("\n", exactSlice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewSample_ChapterOne_RejectsStyleSuggestionWithoutLocatableQuote()
    {
        // 把第一条文风建议的 quote 换成一个正文里没有的句子：该条被拒并留原因码，其余不受影响。
        var tampered = ReviewSampleFixture.ChapterOneResponse.Replace(
            "“风是几级？”",
            "这句话正文里根本没有出现过。",
            StringComparison.Ordinal);
        Assert.NotEqual(ReviewSampleFixture.ChapterOneResponse, tampered);
        _model.Reply(tampered);

        var report = await ReviewSampleAsync("review-sample-ch1-tampered");

        Assert.Contains(
            report.EffectiveRejectedFindings,
            rejected => rejected.Reason.StartsWith(
                "invalid-evidence:quote-mismatch:", StringComparison.Ordinal));
        // 4 处硬伤仍然被采纳（一条被拒不牵连其它）。
        foreach (var needle in new[] { "雨衣颜色", "相框朝向", "动作顺序", "视角矛盾" })
        {
            Assert.Contains(
                report.Findings,
                finding => finding.Explanation.Contains(needle, StringComparison.Ordinal));
        }
    }
}
