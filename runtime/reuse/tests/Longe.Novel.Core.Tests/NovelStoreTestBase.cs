using Longe.Novel.Core;
using LongePlugins.NovelCore;

namespace Longe.Novel.Core.Tests;

/// <summary>novel-core 定向测试基座：临时 home、可信 scope/actor、常用请求构造。</summary>
public abstract class NovelStoreTestBase : IAsyncLifetime
{
    protected string Root { get; private set; } = string.Empty;

    protected NovelScope Scope { get; } = new(NovelScopeDefaults.LocalOwnerId, "longe.novel/test");

    protected NovelScope OtherScope { get; } = new("human:other", "longe.novel/test");

    protected NovelActor Author => new(NovelActorKind.Human, Scope.OwnerId);

    protected NovelActor Agent => new(NovelActorKind.Agent, "session:s-1");

    protected NovelActor TaskActor => new(NovelActorKind.Task, "task:t-1");

    protected LocalNovelStore Store { get; private set; } = null!;

    public Task InitializeAsync()
    {
        Root = Path.Combine(Path.GetTempPath(), "longe-novel-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Store = new LocalNovelStore(Path.Combine(Root, "novels"));
        Store.Startup();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await Store.DisposeAsync();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    protected LocalNovelStore NewStore() => new(Path.Combine(Root, "novels"));

    protected static NovelBlock Block(string id, string text, NovelBlockOwnership ownership = NovelBlockOwnership.Author, bool locked = false)
        => new(id, text, ownership, locked);

    protected async Task<NovelBookView> OpenBookAsync(string title = "雪落长街")
        => await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "open-1",
                title,
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "outline",
                        NovelDocumentKind.Outline,
                        "总纲",
                        [Block("ob1", "第一章：归乡", NovelBlockOwnership.Author)]),
                ],
                Structure:
                [
                    new NovelStructureNode("vol1", NovelStructureNodeKind.Volume, null, "000000", "第一卷"),
                    new NovelStructureNode("ch1", NovelStructureNodeKind.Chapter, "vol1", "000000", "第一章"),
                ]),
            Scope,
            Author);

    protected NovelCommitRequest CreateChapterRequest(string documentId = "ch1", string requestId = "c-1")
        => new(
            requestId,
            new NovelReadSet([], Complete: true),
            new NovelWriteScope("", "", [documentId], [NovelWriteOperation.CreateDocument]),
            [
                new NovelChange(
                    NovelChangeKind.CreateDocument,
                    documentId,
                    NovelDocumentKind.Manuscript,
                    "第一章",
                    InitialBlocks: [Block("c1", "正文第一段", NovelBlockOwnership.AiManaged)]),
            ]);

    protected static NovelCommitRequest WithBook(NovelCommitRequest request, string bookId, string branchId)
        => request with { WriteScope = request.WriteScope with { BookId = bookId, BranchId = branchId } };

    /// <summary>构造派生事务包（默认以单文档为输入）。</summary>
    protected static NovelDerivedPatch DerivedPatch(
        NovelSnapshot snapshot,
        NovelDocumentRevision document,
        string fingerprint,
        IReadOnlyList<StoryClaim>? claims,
        IReadOnlyList<StoryRelationship>? relationships = null,
        string extractorVersion = "fixture-v1")
        => new(
            snapshot,
            new NovelDerivationCoverage(
                extractorVersion,
                fingerprint,
                new Dictionary<string, long> { [document.DocumentId] = document.Revision },
                document.Blocks.Select(b => b.BlockId).ToList(),
                DateTimeOffset.UtcNow),
            Claims: claims,
            Relationships: relationships,
            SourceTaskId: "task:derive");

    /// <summary>派生断言（默认引用文档首块）。</summary>
    protected static StoryClaim DerivedClaim(string claimId, string quote, long revision, string documentId = "ch1", string blockId = "c1")
        => new(
            claimId,
            "lin",
            "经历",
            "事实",
            Kind: StoryClaimKind.Objective,
            Status: StoryClaimStatus.Provisional,
            Sources: [Source(documentId, blockId, revision, quote)]);

    /// <summary>带引文哈希的来源引用。</summary>
    protected static NovelSourceRef Source(string documentId, string blockId, long revision, string quote)
        => new(documentId, blockId, revision, null, LongePlugins.NovelCore.NovelJson.HashText(quote));
}
