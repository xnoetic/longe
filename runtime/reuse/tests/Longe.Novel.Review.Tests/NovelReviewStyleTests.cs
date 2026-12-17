using System.Text.Json;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// #1121 审校文风类发现：提示词判据、确定性检查（口头禅频次 / 对白回声）、
/// 文风建议的可定位引文要求，以及「文风发现不算硬冲突」。
/// </summary>
public sealed class NovelReviewStyleTests : IAsyncLifetime
{
    private const string ChapterId = "chapter-0001";

    private ReviewFixture _fixture = null!;
    private ReviewScriptedModel _model = null!;
    private string _bookId = string.Empty;

    private NovelCaller Caller => _fixture.Caller;

    public async Task InitializeAsync()
    {
        _fixture = await ReviewFixture.CreateAsync();
        _model = new ReviewScriptedModel();
        // 口头禅低于阈值、没有回声对白的正文（正例用的正文在各自的测试里另建书）。
        // 本类的正文都是手写的合成样例。
        _bookId = await _fixture.SeedBookAsync(
            "天黑前要对一次数。她敲了一下风速仪的外壳，听听里面有没有杂音。记录本摊在窗台上，被风掀起一角。");
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private NovelReviewService CreateReview(NovelModelStatus? status = null)
    {
        var resolved = status ?? NovelModelStatus.AvailableOn("test", "review");
        return new NovelReviewService(
            _fixture.Store,
            () => resolved.Available ? _model : null,
            () => resolved);
    }

    /// <summary>建一本只含一章正文的书（每本书用独立 requestId，避免幂等冲突）。</summary>
    private async Task<string> CreateBookWithChapterAsync(string text, string requestId)
    {
        var book = await _fixture.Store.CreateBookAsync(
            new NovelCreateBookRequest(requestId, "文风测试"), _fixture.Scope, _fixture.Author);
        await _fixture.WriteChapterAsync(book.BookId, ChapterId, "第一章", text, $"{requestId}-write");
        return book.BookId;
    }

    private async Task<ReviewReport> ReviewAsync(
        string requestId, string bookId, IReadOnlyList<string> kinds, int maxCalls = 1)
    {
        var snapshot = await _fixture.SnapshotAsync(bookId);
        return await CreateReview().ReviewAsync(
            requestId,
            Caller,
            new ReviewRequest(snapshot, [ChapterId], [], kinds, maxCalls));
    }

    private static string Envelope(string kind, string severity, string explanation, string? quote)
        => JsonSerializer.Serialize(new[]
        {
            new
            {
                documentId = ChapterId,
                kind,
                severity,
                explanation,
                evidence = new[]
                {
                    new { documentId = ChapterId, blockId = "body", quote },
                },
            },
        });

    [Fact]
    public void SystemPrompt_CarriesInChapterChecklistAndStyleCriteria()
    {
        var withStyle = NovelReviewService.BuildSystemPrompt(styleRequested: true);
        var withoutStyle = NovelReviewService.BuildSystemPrompt(styleRequested: false);

        // #1122 章内一致性判据：人物外观 / 物件状态 / 动作顺序 / 指代 / 视角。
        Assert.Contains("同一人物的外观", withStyle, StringComparison.Ordinal);
        Assert.Contains("开合状态", withStyle, StringComparison.Ordinal);
        Assert.Contains("动作顺序", withStyle, StringComparison.Ordinal);
        Assert.Contains("没有前文对象的悬空指代", withStyle, StringComparison.Ordinal);
        Assert.Contains("没抬头", withStyle, StringComparison.Ordinal);
        // 语言层问题只能算文风建议。
        Assert.Contains("缺主语", withStyle, StringComparison.Ordinal);
        Assert.Contains("不得标成硬冲突", withStyle, StringComparison.Ordinal);
        // 没有“必须检出”这类诱导造假的说法。
        Assert.DoesNotContain("必须检出", withStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("必须报", withStyle, StringComparison.Ordinal);

        // #1121 文风判据只在请求了 style 时出现。
        foreach (var criterion in new[] { "段尾", "反复写", "象征", "人物内心", "节奏", "对白" })
        {
            Assert.Contains(criterion, withStyle, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("象征是否被直接点破", withoutStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("对白是不是回声", withoutStyle, StringComparison.Ordinal);
        // 改口：未请求 style 时不得出现「问题：…；改写方向：…」这套文风要求。
        Assert.DoesNotContain("改写方向", withoutStyle, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeterministicStyle_TicBelowThresholdIsNotReported()
    {
        // 正例正文（初始化里）只有 1 次「了一下」：低于最少次数，不报。
        _model.Reply("[]");
        var report = await ReviewAsync(
            "review-style-tic-low", _bookId,
            [.. ReviewCheckKinds.Default, ReviewCheckKinds.Style]);

        Assert.DoesNotContain(
            report.Findings,
            finding => finding.Explanation.Contains("「了一下」在本章出现", StringComparison.Ordinal));
        Assert.Contains(ReviewCheckKinds.Style, report.EffectiveCheckedKinds);
    }

    [Fact]
    public async Task DeterministicStyle_TicAboveThresholdIsReportedAsStyleSuggestion()
    {
        var bookId = await CreateBookWithChapterAsync(
            "雨下大了。她看了一下表，拍了一下雨衣上的水，又跺了一下脚。"
            + "老魏咳了一下，翻了一下记录本，把铅笔在桌上敲了一下，窗户被风推得晃了一下。", "open-style-tic-high");
        _model.Reply("[]");
        var report = await ReviewAsync(
            "review-style-tic-high", bookId,
            [.. ReviewCheckKinds.Default, ReviewCheckKinds.Style]);

        var tic = Assert.Single(
            report.Findings,
            finding => finding.Explanation.Contains("「了一下」在本章出现", StringComparison.Ordinal));
        Assert.Equal(FindingKind.StyleSuggestion, tic.Kind);
        Assert.Equal(FindingSeverity.Minor, tic.Severity);
        // 解释里写清次数、频次与改写方向。
        Assert.Contains("7 次", tic.Explanation, StringComparison.Ordinal);
        Assert.Contains("改写方向", tic.Explanation, StringComparison.Ordinal);
        // 证据仍指向被审正文块。
        Assert.All(tic.Evidence, reference => Assert.Equal(ChapterId, reference.DocumentId));
    }

    [Fact]
    public async Task DeterministicStyle_DialogueEchoIsReportedButPlainAnswerIsNot()
    {
        var echoBook = await CreateBookWithChapterAsync(
            "“灯塔几点亮？”\n“灯塔几点亮。”站长说。", "open-style-echo");
        _model.Reply("[]");
        var echoReport = await ReviewAsync(
            "review-style-echo", echoBook,
            [.. ReviewCheckKinds.Default, ReviewCheckKinds.Style]);

        var echo = Assert.Single(
            echoReport.Findings,
            finding => finding.Explanation.Contains("对白像回声", StringComparison.Ordinal));
        Assert.Equal(FindingKind.StyleSuggestion, echo.Kind);
        Assert.Contains("灯塔几点亮？", echo.Explanation, StringComparison.Ordinal);
        Assert.Contains("改写方向", echo.Explanation, StringComparison.Ordinal);

        // 反例：正常一问一答（改变措辞）不算回声。
        var plainBook = await CreateBookWithChapterAsync(
            "“灯塔几点亮？”\n“天黑就亮。”站长说。", "open-style-echo-plain");
        _model.Reply("[]");
        var plainReport = await ReviewAsync(
            "review-style-echo-plain", plainBook,
            [.. ReviewCheckKinds.Default, ReviewCheckKinds.Style]);
        Assert.DoesNotContain(
            plainReport.Findings,
            finding => finding.Explanation.Contains("对白像回声", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeterministicStyle_NotRunWhenStyleIsNotRequested()
    {
        var bookId = await CreateBookWithChapterAsync(
            "她看了一下表，拍了一下雨衣，老魏咳了一下，翻了一下本子，窗户晃了一下。", "open-style-not-requested");
        _model.Reply("[]");
        // 默认请求（rules/semantic/placeholder）不包含 style：不报文风发现。
        var report = await ReviewAsync("review-style-not-requested", bookId, ReviewCheckKinds.Default);

        Assert.DoesNotContain(
            report.Findings,
            finding => finding.Kind == FindingKind.StyleSuggestion &&
                finding.Explanation.Contains("「了一下」在本章出现", StringComparison.Ordinal));
        Assert.DoesNotContain(ReviewCheckKinds.Style, report.EffectiveCheckedKinds);
    }

    [Fact]
    public async Task ModelStyleSuggestion_WithoutQuoteIsRejectedWithReason()
    {
        _model.Reply(Envelope(
            "style-suggestion", "minor", "问题：段尾套路化；改写方向：删掉一半物件音效。", quote: null));
        var report = await ReviewAsync("review-style-empty-quote", _bookId, ReviewCheckKinds.Default);

        Assert.Empty(report.Findings);
        Assert.Contains("invalid-evidence:style-quote-missing:chapter-0001/body", report.UnknownAreas);
        var rejected = Assert.Single(report.EffectiveRejectedFindings);
        Assert.Equal("invalid-evidence:style-quote-missing:chapter-0001/body", rejected.Reason);
    }

    [Fact]
    public async Task ModelStyleSuggestion_WithLocatableQuoteIsAcceptedAndNeverAHardConflict()
    {
        _model.Reply(Envelope(
            "style-suggestion", "major",
            "问题：段尾套路化——每段都用一声轻响收尾；改写方向：留一处最有力的收尾，其余删掉。",
            quote: "记录本摊在窗台上，被风掀起一角"));
        var report = await ReviewAsync("review-style-quoted", _bookId, ReviewCheckKinds.Default);

        var style = Assert.Single(report.Findings);
        Assert.Equal(FindingKind.StyleSuggestion, style.Kind);
        // 文风建议不可能是硬冲突：批次按 Kind=VerifiableConflict 判 needsRevision，因此不会触发。
        Assert.DoesNotContain(
            report.Findings,
            finding => finding.Kind == FindingKind.VerifiableConflict);
        // 覆盖记账：style 没请求过，不该出现。
        Assert.DoesNotContain(ReviewCheckKinds.Style, report.EffectiveCheckedKinds);
    }

    [Fact]
    public async Task StyleCoverage_ModelUnavailableCountsAsPartialCoverage()
    {
        var unavailable = NovelModelStatus.Unavailable("no-model");
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var service = new NovelReviewService(
            _fixture.Store, () => null, () => unavailable);

        var report = await service.ReviewAsync(
            "review-style-no-model",
            Caller,
            new ReviewRequest(
                snapshot, [ChapterId], [],
                [.. ReviewCheckKinds.Default, ReviewCheckKinds.Style],
                MaxModelCalls: 1));

        // 确定性文风检查跑过了，但模型那半没跑：Style 不得记成已覆盖，并显式记缺口。
        Assert.Contains("style-model-unavailable", report.UnknownAreas);
        Assert.DoesNotContain(ReviewCheckKinds.Style, report.EffectiveCheckedKinds);
        Assert.False(report.CoverageComplete);
    }

    [Fact]
    public async Task StyleCoverage_NoScannedDocumentRecordsItsOwnGap()
    {
        // 请求了 style，但范围内没有任何可扫文档：Style 不能算已覆盖，
        // 并且必须有自己的缺口码（否则「请求了 Style 却没计入覆盖」会没有任何 style-* 缺口）。
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var service = CreateReview();
        var report = await service.ReviewAsync(
            "review-style-no-scanned",
            Caller,
            new ReviewRequest(
                snapshot, ["chapter-does-not-exist"], [],
                [.. ReviewCheckKinds.Default, ReviewCheckKinds.Style],
                MaxModelCalls: 1));

        Assert.Contains("semantic-no-scanned-documents", report.UnknownAreas);
        Assert.Contains("style-no-scanned-documents", report.UnknownAreas);
        Assert.DoesNotContain(ReviewCheckKinds.Style, report.EffectiveCheckedKinds);
        Assert.Empty(_model.Calls);
    }

    [Fact]
    public async Task StyleCoverage_StyleWithoutSemanticHasNoModelHalf()
    {
        // 文风的模型部分固定搭在语义那一次调用上：只请求 style 时不发模型调用，
        // 也不把 style 记成已覆盖，并显式记缺口。
        var bookId = await CreateBookWithChapterAsync(
            "她看了一下表，拍了一下雨衣，老魏咳了一下，翻了一下本子，窗户晃了一下。", "open-style-only");
        var report = await ReviewAsync("review-style-only", bookId, [ReviewCheckKinds.Style]);

        Assert.Empty(_model.Calls);
        Assert.Contains("semantic-not-requested", report.UnknownAreas);
        Assert.Contains("style-model-not-requested", report.UnknownAreas);
        Assert.DoesNotContain(ReviewCheckKinds.Style, report.EffectiveCheckedKinds);
        // 确定性那半仍然跑了（请求了 style 就跑，不依赖模型）。
        Assert.Contains(
            report.Findings,
            finding => finding.Explanation.Contains("「了一下」在本章出现", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StyleCoverage_ZeroBudgetDoesNotClaimStyleCoverage()
    {
        _model.Reply("[]");
        var report = await ReviewAsync(
            "review-style-zero-budget", _bookId,
            [.. ReviewCheckKinds.Default, ReviewCheckKinds.Style], maxCalls: 0);

        Assert.Contains("style-model-calls-not-permitted", report.UnknownAreas);
        Assert.DoesNotContain(ReviewCheckKinds.Style, report.EffectiveCheckedKinds);
        Assert.Empty(_model.Calls);
    }
}
