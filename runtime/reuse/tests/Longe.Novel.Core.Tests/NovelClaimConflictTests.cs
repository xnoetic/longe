using Longe.Novel.Core;

namespace Longe.Novel.Core.Tests;

/// <summary>
/// N04/N05（#1046）：两个来源互相矛盾的断言必须都保留（各自的证据与语义），不能按条数投票，
/// 也不能由派生把其中一条覆盖掉；作者标记冲突只改被标记的那一条，另一条与双方证据都留着。
/// </summary>
public sealed class NovelClaimConflictTests : NovelStoreTestBase
{
    private async Task<(string BookId, NovelDocumentRevision Chapter)> SeedChapterWithTwoBlocksAsync()
    {
        var book = await OpenBookAsync();
        var request = new NovelCommitRequest(
            "c-1",
            new NovelReadSet([], Complete: true),
            new NovelWriteScope("", "", ["ch1"], [NovelWriteOperation.CreateDocument]),
            [
                new NovelChange(
                    NovelChangeKind.CreateDocument,
                    "ch1",
                    NovelDocumentKind.Manuscript,
                    "第一章",
                    InitialBlocks:
                    [
                        Block("c1", "林昭在雪里看见守夜人的灯。", NovelBlockOwnership.AiManaged),
                        Block("c2", "货郎说那盏灯是他挂的。", NovelBlockOwnership.AiManaged),
                    ]),
            ]);
        var commit = await Store.CommitAsync(WithBook(request, book.BookId, "main"), Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, commit.Status);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        return (book.BookId, chapter);
    }

    private static StoryClaim Claim(string claimId, string objectText, NovelSourceRef source)
        => new(
            claimId,
            "lin",
            "身世",
            objectText,
            Kind: StoryClaimKind.Objective,
            Status: StoryClaimStatus.Provisional,
            Sources: [source]);

    private async Task PublishAsync(string bookId, NovelDocumentRevision chapter, string claimId, StoryClaim claim)
    {
        var snapshot = (await Store.GetSnapshotAsync(bookId, "main", Scope, Author))!;
        var patch = DerivedPatch(snapshot, chapter, "fp-" + claimId, [claim]);
        var result = await Store.PublishDerivedAsync(patch, "d-" + claimId, Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    /// <summary>同一主体+谓词、两条互斥客体、来自不同块：两条都留着，谁也不被投票比下去。</summary>
    [Fact]
    public async Task MutuallyExclusiveClaimsFromTwoSources_AreBothRetainedWithoutVoting()
    {
        var (bookId, chapter) = await SeedChapterWithTwoBlocksAsync();
        var first = Claim("cl-a", "身世是守夜人之后", Source("ch1", "c1", chapter.Revision, "林昭在雪里看见守夜人的灯。"));
        var second = Claim("cl-b", "身世是货郎之后", Source("ch1", "c2", chapter.Revision, "货郎说那盏灯是他挂的。"));

        await PublishAsync(bookId, chapter, "cl-a", first);
        await PublishAsync(bookId, chapter, "cl-b", second);

        var snapshot = (await Store.GetSnapshotAsync(bookId, "main", Scope, Author))!;
        var result = await Store.QueryClaimsAsync(new StoryClaimQuery(snapshot, EntityId: "lin"), Scope, Author);

        Assert.Equal(2, result.Claims.Count);
        Assert.All(result.Claims, claim => Assert.Equal(StoryClaimStatus.Provisional, claim.Status));
        // 两条各自保留自己的客体文本与来源，没有任何一条被合并/覆盖。
        var byId = result.Claims.ToDictionary(claim => claim.ClaimId, StringComparer.Ordinal);
        Assert.Equal("身世是守夜人之后", byId["cl-a"].ObjectText);
        Assert.Equal("身世是货郎之后", byId["cl-b"].ObjectText);
        Assert.Equal("c1", Assert.Single(byId["cl-a"].Sources!).BlockId);
        Assert.Equal("c2", Assert.Single(byId["cl-b"].Sources!).BlockId);
        Assert.Empty(result.UnresolvedClaimIds);
    }

    /// <summary>作者只对一条标记冲突：另一条状态与证据都不受影响，被标记那条保留双方证据。</summary>
    [Fact]
    public async Task ContestOneClaim_LeavesTheOtherUntouchedAndKeepsBothEvidenceSets()
    {
        var (bookId, chapter) = await SeedChapterWithTwoBlocksAsync();
        await PublishAsync(
            bookId,
            chapter,
            "cl-a",
            Claim("cl-a", "身世是守夜人之后", Source("ch1", "c1", chapter.Revision, "林昭在雪里看见守夜人的灯。")));
        await PublishAsync(
            bookId,
            chapter,
            "cl-b",
            Claim("cl-b", "身世是货郎之后", Source("ch1", "c2", chapter.Revision, "货郎说那盏灯是他挂的。")));

        var snapshot = (await Store.GetSnapshotAsync(bookId, "main", Scope, Author))!;
        var before = (await Store.QueryClaimsAsync(new StoryClaimQuery(snapshot, EntityId: "lin"), Scope, Author))
            .Claims.Single(claim => claim.ClaimId == "cl-a");

        var contested = await Store.DecideClaimAsync(
            new StoryClaimDecision(
                bookId,
                "main",
                "cl-a",
                StoryClaimDecisionKind.Contest,
                "两条来源互斥",
                [Source("ch1", "c2", chapter.Revision, "货郎说那盏灯是他挂的。")]),
            before.Revision,
            "dec-contest",
            Scope,
            Author);

        Assert.Equal(StoryClaimStatus.Contested, contested.Status);
        // 冲突不改语义类别，也不删任何一方的证据：原来源 + 补充证据都在。
        Assert.Equal(StoryClaimKind.Objective, contested.Kind);
        Assert.Equal(2, contested.Sources!.Count);

        var after = (await Store.QueryClaimsAsync(
                new StoryClaimQuery((await Store.GetSnapshotAsync(bookId, "main", Scope, Author))!, EntityId: "lin"),
                Scope,
                Author))
            .Claims.ToDictionary(claim => claim.ClaimId, StringComparer.Ordinal);
        Assert.Equal(2, after.Count);
        Assert.Equal(StoryClaimStatus.Provisional, after["cl-b"].Status);
        Assert.Single(after["cl-b"].Sources!);
        Assert.Equal("身世是货郎之后", after["cl-b"].ObjectText);
    }
}
