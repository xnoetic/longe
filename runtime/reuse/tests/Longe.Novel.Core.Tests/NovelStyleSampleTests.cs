using Longe.Novel.Core;

namespace Longe.Novel.Core.Tests;

/// <summary>
/// 作者范文/反例的上限与标签准入（#1121 建议方向 2）：服务端权威校验，超限必须被拒。
/// </summary>
public sealed class NovelStyleSampleTests : NovelStoreTestBase
{
    /// <summary>在当前文档上提交一批块补丁（作者的常规保存通道）。</summary>
    private async Task<NovelCommitResult> PatchAsync(
        string bookId, string documentId, params NovelBlock[] blocks)
    {
        var document = (await Store.GetDocumentAsync(new NovelDocumentQuery(bookId, "main", documentId), Scope, Author))!;
        return await Store.CommitAsync(
            new NovelCommitRequest(
                $"style-{Guid.NewGuid():N}",
                new NovelReadSet([new NovelDocumentRef(documentId, document.Revision)]),
                new NovelWriteScope(bookId, "main", [documentId], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        documentId,
                        ExpectedRevision: document.Revision,
                        BlockPatches:
                        [
                            .. blocks.Select(block => new NovelBlockPatch(
                                block.BlockId, NovelBlockPatchKind.Upsert, block.Text,
                                Ownership: block.Ownership, BlockKind: block.BlockKind)),
                        ]),
                ]),
            Scope,
            Author);
    }

    private static NovelBlock Sample(int index, string text = "范文正文：她把伞收起来，抖了两下。",
        NovelBlockOwnership ownership = NovelBlockOwnership.Author)
        => new($"style-sample-{index}", text, ownership, false, "style-sample");

    private static NovelBlock Counter(int index, string text = "反例正文：她心里五味杂陈。")
        => new($"style-counter-{index}", text, NovelBlockOwnership.Author, false, "style-counter-sample");

    [Fact]
    public async Task Commit_ThreeSamplesAndTwoCounters_IsAccepted()
    {
        var book = await OpenBookAsync();

        var result = await PatchAsync(
            book.BookId, "outline", [Sample(1), Sample(2), Sample(3), Counter(1), Counter(2)]);

        Assert.Equal(NovelCommitStatus.Committed, result.Status);
        var document = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author))!;
        Assert.Equal(5, document.Blocks.Count(b => b.BlockKind is not null));
    }

    [Fact]
    public async Task Commit_FourthSample_IsRejected()
    {
        var book = await OpenBookAsync();
        Assert.Equal(
            NovelCommitStatus.Committed,
            (await PatchAsync(book.BookId, "outline", [Sample(1), Sample(2), Sample(3), Counter(1)])).Status);

        var failure = await Assert.ThrowsAsync<NovelException>(
            () => PatchAsync(book.BookId, "outline", [Sample(4)]));

        Assert.Equal(NovelErrorCodes.InvalidRequest, failure.Failure.Code);
        Assert.Contains("范文最多 3 段", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Commit_ThirdCounterSample_IsRejected()
    {
        var book = await OpenBookAsync();
        Assert.Equal(
            NovelCommitStatus.Committed,
            (await PatchAsync(book.BookId, "outline", [Counter(1), Counter(2)])).Status);

        var failure = await Assert.ThrowsAsync<NovelException>(
            () => PatchAsync(book.BookId, "outline", [Counter(3)]));

        Assert.Equal(NovelErrorCodes.InvalidRequest, failure.Failure.Code);
        Assert.Contains("反例最多 2 段", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Commit_OversizeSample_IsRejected()
    {
        var book = await OpenBookAsync();
        var text = new string('字', NovelStyleSamples.MaxCharacters + 1);

        var failure = await Assert.ThrowsAsync<NovelException>(
            () => PatchAsync(book.BookId, "outline", [Sample(1, text)]));

        Assert.Equal(NovelErrorCodes.InvalidRequest, failure.Failure.Code);
        Assert.Contains("超过 1500 字", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Commit_SampleWithForeignBlockId_IsRejected()
    {
        var book = await OpenBookAsync();

        var failure = await Assert.ThrowsAsync<NovelException>(
            () => PatchAsync(book.BookId, "outline", [
                new NovelBlock("sample-one", "范文正文", NovelBlockOwnership.Author, false, "style-sample"),
            ]));

        Assert.Equal(NovelErrorCodes.InvalidRequest, failure.Failure.Code);
        Assert.Contains("style-sample-", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Commit_AiManagedBlocksWithStyleKind_AreNotCountedAsSamples()
    {
        var book = await OpenBookAsync();

        // 四个 AI 管理块带同一 BlockKind：它们只是普通基线文本，不占作者的范文名额。
        var result = await PatchAsync(
            book.BookId, "outline",
            [
                Sample(1), Sample(2), Sample(3),
                Sample(4, "AI 写的", NovelBlockOwnership.AiManaged),
                Sample(5, "AI 写的", NovelBlockOwnership.AiManaged),
            ]);

        Assert.Equal(NovelCommitStatus.Committed, result.Status);
        var document = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author))!;
        Assert.Null(NovelStyleSamples.Validate(document.Blocks));
        Assert.Single(document.Blocks, b => b.BlockId == "style-sample-4");
    }

    [Fact]
    public void Validate_ReportsNullForPlainDocuments()
    {
        Assert.Null(NovelStyleSamples.Validate([Block("ob1", "第一章：归乡")]));
    }
}
