using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// 审校引文的定位规则（#1122 补修）：精确 ordinal 优先，失败后按空白不敏感再试一次；
/// 命中后把区间映射回原文，`QuoteHash` 对原文切片求哈希。
/// </summary>
/// <remarks>
/// 早先一次真实试跑里，模型把相邻两段拼成一句（丢掉了段落之间的空行），内容逐字正确却被
/// <c>invalid-evidence:quote-mismatch</c> 误拒，一条 major 的章内矛盾因此丢失。
/// 下面的正文都是手写的合成样例，模仿这种引文形态。
/// </remarks>
public sealed class NovelReviewQuoteLocationTests : IAsyncLifetime
{
    private const string ChapterId = "chapter-0001";

    private ReviewFixture _fixture = null!;
    private ReviewScriptedModel _model = null!;

    private NovelCaller Caller => _fixture.Caller;

    public async Task InitializeAsync()
    {
        _fixture = await ReviewFixture.CreateAsync();
        _model = new ReviewScriptedModel();
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private async Task<ReviewReport> ReviewAsync(
        string requestId, string bookId, string quote, string kind = "verifiable-conflict")
    {
        var snapshot = await _fixture.SnapshotAsync(bookId);
        _model.Reply(JsonSerializer.Serialize(new[]
        {
            new
            {
                documentId = ChapterId,
                kind,
                severity = "major",
                explanation = "测试用发现",
                evidence = new[] { new { documentId = ChapterId, blockId = "body", quote } },
            },
        }));
        return await new NovelReviewService(
                _fixture.Store, () => _model, () => NovelModelStatus.AvailableOn("test", "review"))
            .ReviewAsync(
                requestId, Caller,
                new ReviewRequest(snapshot, [ChapterId], [], ReviewCheckKinds.Default, MaxModelCalls: 1));
    }

    private async Task<string> BookAsync(string text, string requestId)
    {
        var book = await _fixture.Store.CreateBookAsync(
            new NovelCreateBookRequest(requestId, "引文定位测试"), _fixture.Scope, _fixture.Author);
        await _fixture.WriteChapterAsync(book.BookId, ChapterId, "第一章", text, $"{requestId}-write");
        return book.BookId;
    }

    private static string HashText(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public async Task Quote_AcrossParagraphsIsLocatedByWhitespaceNormalization()
    {
        const string text = "海面上起了白浪，那只浮标早就看不见了。\n\n她没有再找。\n";
        var bookId = await BookAsync(text, "open-quote-cross-paragraph");

        // 模型把相邻两段拼成一句（丢掉 "\n\n"）——早先试跑里见过的形态。
        var report = await ReviewAsync(
            "review-quote-cross-paragraph", bookId, "海面上起了白浪，那只浮标早就看不见了。她没有再找。");

        var finding = Assert.Single(report.Findings);
        var reference = Assert.Single(finding.Evidence);
        // 区间映射回原文：切片保留了段落间的空行。
        Assert.NotNull(reference.Span);
        var slice = text.Substring(reference.Span!.Start, reference.Span.Length);
        Assert.Equal("海面上起了白浪，那只浮标早就看不见了。\n\n她没有再找。", slice);
        Assert.Contains("\n\n", slice, StringComparison.Ordinal);
        // QuoteHash 是对**原文切片**的哈希，不是对模型给的 quote 的哈希。
        Assert.Equal(HashText(slice), reference.QuoteHash);
        Assert.Empty(report.EffectiveRejectedFindings);
    }

    [Fact]
    public async Task Quote_WhitespaceOnlyDifferencesStillLocate()
    {
        const string text = "她把百叶箱的门扣上，\n\n抄下读数。\n";
        var bookId = await BookAsync(text, "open-quote-whitespace");

        // 换行变空格 + 多空格。
        var report = await ReviewAsync(
            "review-quote-whitespace", bookId, "她把百叶箱的门扣上，   抄下读数。");

        var reference = Assert.Single(Assert.Single(report.Findings).Evidence);
        Assert.Equal(HashText("她把百叶箱的门扣上，\n\n抄下读数。"), reference.QuoteHash);
    }

    [Fact]
    public async Task Quote_ExactMatchKeepsQuoteHashEqualToTheQuote()
    {
        const string text = "她穿一件旧的橙色雨衣，袖口卷到了手腕上。\n";
        const string quote = "她穿一件旧的橙色雨衣，袖口卷到了手腕上。";
        var bookId = await BookAsync(text, "open-quote-exact");

        var report = await ReviewAsync("review-quote-exact", bookId, quote);

        var reference = Assert.Single(Assert.Single(report.Findings).Evidence);
        Assert.Equal(HashText(quote), reference.QuoteHash);
        Assert.Equal(text.IndexOf(quote, StringComparison.Ordinal), reference.Span!.Start);
        Assert.Equal(quote.Length, reference.Span.Length);
    }

    [Fact]
    public async Task Quote_WithNonWhitespaceDifferenceIsStillRejected()
    {
        const string text = "海面上起了白浪，那只浮标早就看不见了。\n\n她没有再找。\n";
        var bookId = await BookAsync(text, "open-quote-mismatch");

        // 去空白后仍不是正文的子串（「再看」≠「再找」）：照样拒绝，原因码不变。
        var report = await ReviewAsync(
            "review-quote-mismatch", bookId, "海面上起了白浪，那只浮标早就看不见了。她没有再看。");

        Assert.Empty(report.Findings);
        Assert.Contains("invalid-evidence:quote-mismatch:chapter-0001/body", report.UnknownAreas);
        var rejected = Assert.Single(report.EffectiveRejectedFindings);
        Assert.Equal("invalid-evidence:quote-mismatch:chapter-0001/body", rejected.Reason);
    }

    [Fact]
    public async Task Quote_WhitespaceInsensitiveLocationAppliesToBaselineEvidenceToo()
    {
        // 基线（契约）证据走同一条定位规则：跨段落拼接同样能命中。
        var contractText = "# 创作契约\n\n- 故事承诺：一个刚到海岛气象站的年轻观测员。\n\n- 方向关卡：需作者拍板。\n";
        var book = await _fixture.Store.CreateBookAsync(
            new NovelCreateBookRequest("open-quote-baseline", "引文定位测试-基线"),
            _fixture.Scope, _fixture.Author);
        await _fixture.WriteChapterAsync(
            book.BookId, ChapterId, "第一章", "沈砚在雪夜收尸。", "open-quote-baseline-write");
        await _fixture.PinContractAsync(
            book.BookId, "creative-contract", "契约草稿：条款待定。", contractText);

        _model.Reply(JsonSerializer.Serialize(new[]
        {
            new
            {
                documentId = ChapterId,
                kind = "needs-confirmation",
                severity = "minor",
                explanation = "与契约的承诺不一致",
                evidence = new object[]
                {
                    new
                    {
                        documentId = "creative-contract",
                        blockId = "contract-body",
                        quote = "- 故事承诺：一个刚到海岛气象站的年轻观测员。- 方向关卡：需作者拍板。",
                    },
                    new { documentId = ChapterId, blockId = "body", quote = "沈砚在雪夜收尸" },
                },
            },
        }));
        var snapshot = await _fixture.SnapshotAsync(book.BookId);
        var report = await new NovelReviewService(
                _fixture.Store, () => _model, () => NovelModelStatus.AvailableOn("test", "review"))
            .ReviewAsync(
                "review-quote-baseline", Caller,
                new ReviewRequest(snapshot, [ChapterId], [], ReviewCheckKinds.Default, MaxModelCalls: 1));

        var finding = Assert.Single(report.Findings);
        var baseline = Assert.Single(finding.EffectiveBaselineEvidence);
        Assert.Equal(HashText("- 故事承诺：一个刚到海岛气象站的年轻观测员。\n\n- 方向关卡：需作者拍板。"),
            baseline.QuoteHash);
        Assert.Empty(report.EffectiveRejectedFindings);
    }
}
