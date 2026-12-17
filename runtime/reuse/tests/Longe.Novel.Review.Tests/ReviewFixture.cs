using Cordis;
using Longe.Novel.Core;
using Longe.Novel.Production;
using LongePlugins.NovelCore;

namespace Longe.Novel.Review.Tests;

/// <summary>真实 core 权威 fixture（novel-core 插件 + 临时 home）。</summary>
public sealed class ReviewFixture : IAsyncDisposable
{
    private readonly Cordis.Context _context = new();
    private readonly string _home;

    private ReviewFixture(string home) => _home = home;

    /// <summary>可信作用域。</summary>
    public NovelScope Scope { get; } = new(NovelScopeDefaults.LocalOwnerId, "longe.novel/review-tests");

    /// <summary>作者。</summary>
    public NovelActor Author => new(NovelActorKind.Human, Scope.OwnerId);

    /// <summary>Agent（session 主体；只能改 AI 管理的块）。</summary>
    public NovelActor Agent { get; } = new(NovelActorKind.Agent, "session:agent-1");

    /// <summary>core 存储。</summary>
    public INovelStore Store { get; private set; } = null!;

    /// <summary>core 后台维护 seam（自动聚合订阅用）。</summary>
    public INovelMaintenanceService Maintenance { get; private set; } = null!;

    /// <summary>调用者。</summary>
    public NovelCaller Caller => new(Scope, Author);

    /// <summary>Agent 调用者（不带作者权威）。</summary>
    public NovelCaller AgentCaller => new(Scope, Agent);

    /// <summary>创建 fixture。</summary>
    public static async Task<ReviewFixture> CreateAsync()
    {
        var home = Path.Combine(
            Path.GetTempPath(), "longe-novel-review-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        var fixture = new ReviewFixture(home);
        var handle = fixture._context.Plugin(
            new NovelCorePlugin(), new NovelCoreOptions { Root = Path.Combine(home, "novels") });
        await handle.Completion;
        fixture.Store = fixture._context.Require<INovelStore>();
        fixture.Maintenance = fixture._context.Require<INovelMaintenanceService>();
        return fixture;
    }

    /// <summary>创建书 + 一章正文 + 结构节点。</summary>
    public async Task<string> SeedBookAsync(string text = "沈砚在雪夜收尸。")
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest("open-1", "雪落长街"), Scope, Author);
        await AuthorWriteAsync(book.BookId, "chapter-0001", "第一章", text, "seed-1");
        return book.BookId;
    }

    /// <summary>作者写/改一章正文（含结构节点）。</summary>
    public async Task WriteChapterAsync(
        string bookId, string documentId, string title, string text, string requestId)
    {
        var document = await Store.GetDocumentAsync(
            new NovelDocumentQuery(bookId, "main", documentId), Scope, Author);
        var change = document is null
            ? new NovelChange(
                NovelChangeKind.CreateDocument,
                DocumentId: documentId,
                DocumentKind: NovelDocumentKind.Manuscript,
                Title: title,
                ExpectedRevision: 0,
                InitialBlocks: [new NovelBlock("body", text)])
            : new NovelChange(
                NovelChangeKind.PatchBlocks,
                DocumentId: documentId,
                ExpectedRevision: document.Revision,
                BlockPatches:
                [
                    new NovelBlockPatch(document.Blocks[0].BlockId, NovelBlockPatchKind.Upsert, text),
                ]);
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                requestId,
                new NovelReadSet(document is null ? [] : [new NovelDocumentRef(documentId, document.Revision)]),
                new NovelWriteScope(
                    bookId, "main", [documentId],
                    [
                        document is null ? NovelWriteOperation.CreateDocument : NovelWriteOperation.EditBlocks,
                        NovelWriteOperation.ChangeStructure,
                    ]),
                [
                    change,
                    new NovelChange(
                        NovelChangeKind.EditStructure,
                        Structure: new NovelStructureEdit(
                            $"chapter-node-{documentId["chapter-".Length..]}",
                            NovelStructureEditKind.Upsert,
                            NovelStructureNodeKind.Chapter,
                            ParentId: null,
                            OrderKey: "000001",
                            Title: title,
                            DocumentId: documentId)),
                ],
                BaseSnapshot: snapshot,
                Message: "author write"),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    private Task AuthorWriteAsync(
        string bookId, string documentId, string title, string text, string requestId)
        => WriteChapterAsync(bookId, documentId, title, text, requestId);

    /// <summary>
    /// 建一本带**钉住创作契约**的书（#1118 回放用，对应真实试写里“契约 r2 已钉住”的状态）：
    /// 契约先落一版草稿，再用作者决策提交把 Intent 基线跟到新写入的修订（<c>IntentFollowsWrite</c>），
    /// 因此 <c>Snapshot().IntentRevision</c> 指向契约的新修订而不是 r1 草稿。
    /// </summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="contractId">契约文档 id（真实数据里是 <c>creative-contract</c>）。</param>
    /// <param name="draftText">契约 r1 草稿正文（随后会被覆盖，只用于让 r1 真实存在）。</param>
    /// <param name="pinnedText">契约钉住修订（r2）正文。</param>
    public async Task PinContractAsync(
        string bookId, string contractId, string draftText, string pinnedText)
    {
        var book = await Store.GetDocumentAsync(
            new NovelDocumentQuery(bookId, "main", contractId), Scope, Author);
        if (book is null)
        {
            await CreateWorldDocumentAsync(bookId, contractId, "创作契约", draftText, "seed-contract-r1");
        }

        // 作者决策：契约新修订 + Intent 跟写（同一次 core 提交，指针与正文不会错位）。
        await PatchContractAsync(bookId, contractId, pinnedText, "seed-contract-pin", followsWrite: true);
    }

    /// <summary>再改一次契约正文，让 head 越过钉住的修订（证明证据只认钉住修订）。</summary>
    public Task AdvanceContractHeadAsync(string bookId, string contractId, string text, string requestId)
        => PatchContractAsync(bookId, contractId, text, requestId, followsWrite: false);

    private async Task<long> PatchContractAsync(
        string bookId, string contractId, string text, string requestId, bool followsWrite)
    {
        var document = await Store.GetDocumentAsync(
            new NovelDocumentQuery(bookId, "main", contractId), Scope, Author)
            ?? throw new InvalidOperationException($"document {contractId} not found");
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                requestId,
                new NovelReadSet([new NovelDocumentRef(contractId, document.Revision)]),
                new NovelWriteScope(
                    bookId, "main", [contractId],
                    [NovelWriteOperation.EditBlocks, NovelWriteOperation.UpdateAuthorIntent]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        DocumentId: contractId,
                        ExpectedRevision: document.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(document.Blocks[0].BlockId, NovelBlockPatchKind.Upsert, text),
                        ]),
                ],
                BaseSnapshot: snapshot,
                Message: "author contract write",
                BaselineUpdate: followsWrite
                    ? new NovelBaselineRefUpdate(
                        Intent: new NovelDocumentRef(contractId, 0),
                        ExpectedIntent: snapshot.IntentRevision,
                        IntentFollowsWrite: true)
                    : null),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
        return result.Receipt!.DocumentRevisions[contractId];
    }

    /// <summary>作者建一篇非正文文档（契约/设定等 <see cref="NovelDocumentKind.World"/>）。</summary>
    public async Task CreateWorldDocumentAsync(
        string bookId, string documentId, string title, string text, string requestId)
    {
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                requestId,
                new NovelReadSet([]),
                new NovelWriteScope(bookId, "main", [documentId], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        DocumentId: documentId,
                        DocumentKind: NovelDocumentKind.World,
                        Title: title,
                        ExpectedRevision: 0,
                        InitialBlocks: [new NovelBlock("contract-body", text)]),
                ],
                BaseSnapshot: snapshot,
                Message: "author seeds world document"),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    /// <summary>
    /// 作者建一篇**块归 AI 管理**的场景文档：Agent 在授权范围内可以改它，而作者块仍受核心写入规则保护。
    /// 同源冲突用例需要“Agent 真的改了同一来源文档”这一事实。
    /// </summary>
    public async Task<string> CreateAiManagedDocumentAsync(
        string bookId, string documentId, string title, string text, string requestId)
    {
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                requestId,
                new NovelReadSet([]),
                new NovelWriteScope(bookId, "main", [documentId], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        DocumentId: documentId,
                        DocumentKind: NovelDocumentKind.World,
                        Title: title,
                        ExpectedRevision: 0,
                        InitialBlocks: [new NovelBlock("body", text, NovelBlockOwnership.AiManaged)]),
                ],
                BaseSnapshot: snapshot,
                Message: "author seeds ai-managed document"),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
        return documentId;
    }

    /// <summary>作者改某个已有文档的正文块（不碰结构）。</summary>
    public Task AuthorPatchAsync(string bookId, string documentId, string text, string requestId)
        => PatchAsAsync(Author, bookId, documentId, text, requestId);

    /// <summary>Agent 改自己管理的块（作者块仍会被核心拒绝）。</summary>
    public Task AgentWriteAsync(string bookId, string documentId, string text, string requestId)
        => PatchAsAsync(Agent, bookId, documentId, text, requestId);

    private async Task PatchAsAsync(
        NovelActor actor, string bookId, string documentId, string text, string requestId)
    {
        var document = await Store.GetDocumentAsync(
            new NovelDocumentQuery(bookId, "main", documentId), Scope, actor)
            ?? throw new InvalidOperationException($"document {documentId} not found");
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, actor)
            ?? throw new InvalidOperationException("book not found");
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                requestId,
                new NovelReadSet([new NovelDocumentRef(documentId, document.Revision)]),
                new NovelWriteScope(bookId, "main", [documentId], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        DocumentId: documentId,
                        ExpectedRevision: document.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(document.Blocks[0].BlockId, NovelBlockPatchKind.Upsert, text),
                        ]),
                ],
                BaseSnapshot: snapshot,
                Message: $"{actor.Kind} patch"),
            Scope, actor);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    /// <summary>
    /// 用**真实**文档修订构造一次改动（revision/contentHash/blockIds 都来自存储）：
    /// 影响分析现在会核对这几项，测试不能再写死假哈希。
    /// </summary>
    public async Task<NovelChangedDocument> ChangedAsync(string bookId, string documentId, string branchId = "main")
    {
        var document = await Store.GetDocumentAsync(
            new NovelDocumentQuery(bookId, branchId, documentId), Scope, Author)
            ?? throw new InvalidOperationException($"document {documentId} not found");
        return new NovelChangedDocument(
            documentId,
            document.Revision - 1,
            document.Revision,
            document.ContentHash,
            [.. document.Blocks.Select(block => block.BlockId)]);
    }

    /// <summary>
    /// 取该文档最近一次 core 提交的**真实** transactionId 与它在 outbox 里的完整 changes。
    /// 影响分析现在会核对“事务来自 core outbox 且 changes 完全一致”，测试不能自造 tx/哈希。
    /// </summary>
    public async Task<(string TransactionId, IReadOnlyList<NovelChangedDocument> Changes)> LastCommitAsync(
        string bookId, string documentId, string branchId = "main")
    {
        var events = new List<NovelOutboxEvent>();
        var sequence = 0L;
        while (true)
        {
            var page = await Store.ReadOutboxAsync(
                new NovelOutboxQuery(bookId, branchId, sequence, Max: 512), Scope, Author);
            if (page.Count == 0)
            {
                break;
            }

            events.AddRange(page);
            sequence = page[^1].Sequence;
            if (page.Count < 512)
            {
                break;
            }
        }

        var target = events.LastOrDefault(evt =>
            evt.Kind == NovelOutboxEventKind.DocumentCommitted
            && string.Equals(evt.Document?.DocumentId, documentId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"no commit event for {documentId}");
        var changes = events
            .Where(evt => string.Equals(evt.TransactionId, target.TransactionId, StringComparison.Ordinal)
                && evt.Kind == NovelOutboxEventKind.DocumentCommitted
                && evt.Document is not null)
            .Select(evt => new NovelChangedDocument(
                evt.Document!.DocumentId,
                evt.Document.PreviousRevision,
                evt.Document.Revision,
                evt.Document.ContentHash,
                evt.Document.ChangedBlockIds))
            .ToList();
        return (target.TransactionId, changes);
    }

    /// <summary>以真实提交事务构造影响分析请求。</summary>
    public async Task<ImpactAnalysisRequest> ImpactRequestAsync(
        string bookId, string documentId, string userIntent, string branchId = "main")
    {
        var (transactionId, changes) = await LastCommitAsync(bookId, documentId, branchId);
        return new ImpactAnalysisRequest(bookId, branchId, transactionId, changes, userIntent);
    }

    /// <summary>读快照。</summary>
    public async Task<NovelSnapshot> SnapshotAsync(string bookId)
        => await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");

    /// <summary>
    /// 账项目标文档当前修订。豁免必须带回作者看到的目标修订（服务侧与当前快照不一致即 409），
    /// 测试在“此刻豁免”的场景里用它模拟作者刚读到的快照。
    /// </summary>
    public async Task<long> TargetRevisionAsync(string bookId, ImpactItem item)
    {
        var snapshot = await SnapshotAsync(bookId);
        return snapshot.DocumentRevisions.TryGetValue(item.TargetDocumentId, out var revision)
            ? revision
            : throw new InvalidOperationException($"{item.TargetDocumentId} 不在快照里");
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _context.DisposeAsync();
        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>确定性脚本模型（N09 审校/影响扫描用）。</summary>
public sealed class ReviewScriptedModel : INovelGenerationModel
{
    private readonly Queue<string> _replies = new();

    public List<NovelGenerationRequest> Calls { get; } = [];

    public ReviewScriptedModel Reply(string json)
    {
        _replies.Enqueue(json);
        return this;
    }

    public ValueTask<string> GenerateAsync(
        NovelGenerationRequest request, CancellationToken cancellation = default)
    {
        Calls.Add(request);
        if (_replies.Count == 0)
        {
            throw new InvalidOperationException($"no scripted reply for {request.MemoKey}");
        }

        return ValueTask.FromResult(_replies.Dequeue());
    }
}
