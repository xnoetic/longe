using Longe.Novel.Core;

namespace Longe.Novel.Core.Tests;

/// <summary>
/// N03 规范字段 schema 的行为红线：**只拒绝明确错误**——谓词空、客体空、未知更高版本。
/// 规范键写在未登记它的种类上，就是那个种类的自定义谓词，照常落盘：整批派生不能因为
/// 一条正常用词（「沈砚 状态 重伤」「沈砚 归属 青云门」）被判错而全批写不进去。
/// </summary>
public sealed class NovelArchiveSchemaBehaviorTests : NovelStoreTestBase
{
    /// <summary>
    /// 人物上写「状态」「归属」两条规范键断言 + 一条普通断言，放在同一个派生 patch 里：
    /// 整批必须成功，且三条都能查到。旧规则会把这类用词判成 InvalidRequest 并整批抛错，
    /// 由此卡死 N04 抽取结果。
    /// </summary>
    [Fact]
    public async Task CanonicalKeyOfAnotherKind_IsCustomThere_AndBatchIsPersisted()
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "open-custom-key",
                "规范键当自定义谓词",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [Block("c1", "雪落长街的第一段", NovelBlockOwnership.Author)]),
                ]),
            Scope,
            Author);
        await Store.UpsertEntityAsync(
            book.BookId,
            "main",
            new StoryEntity("shen", StoryEntityKind.Character, "沈砚", ["小七"]),
            expectedRevision: 0,
            requestId: "entity-shen",
            Scope,
            Author);

        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var source = Source("ch1", "c1", chapter.Revision, chapter.Blocks[0].Text);
        StoryClaim ClaimOf(string id, string predicate, string objectText) => new(
            id,
            "shen",
            predicate,
            objectText,
            Kind: StoryClaimKind.Objective,
            Status: StoryClaimStatus.Provisional,
            Sources: [source]);

        var publish = await Store.PublishDerivedAsync(
            DerivedPatch(
                snapshot,
                chapter,
                "fp-custom-key",
                [
                    ClaimOf("shen-state", "状态", "重伤"),
                    ClaimOf("shen-owner", "归属", "青云门"),
                    ClaimOf("shen-motive", "动机", "查清旧案"),
                ]),
            "d-custom-key",
            Scope,
            TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, publish.Status);

        var current = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var stored = await Store.QueryClaimsAsync(new StoryClaimQuery(current, Limit: 50), Scope, Author);
        Assert.Equal(
            ["shen-motive", "shen-owner", "shen-state"],
            stored.Claims.Select(entry => entry.ClaimId).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("重伤", stored.Claims.Single(entry => entry.ClaimId == "shen-state").ObjectText);
        Assert.Equal("青云门", stored.Claims.Single(entry => entry.ClaimId == "shen-owner").ObjectText);
        Assert.Empty(stored.UnresolvedClaimIds);
    }
}
