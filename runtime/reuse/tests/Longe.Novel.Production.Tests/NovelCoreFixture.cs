using Cordis;
using Longe.Novel.Core;
using LongePlugins.NovelCore;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// 真实 core 权威 fixture：用 novel-core 插件（<see cref="NovelCorePlugin"/>）在临时 home 下
/// 装出真实的 <see cref="INovelStore"/>（持久 journal/CAS/幂等/附属记录），
/// 而不是测试替身。生产合同（N01/N03）由该 provider 唯一解释，测试只经公开 API 驱动。
/// </summary>
public sealed class NovelCoreFixture : IAsyncDisposable
{
    private readonly Cordis.Context _context = new();
    private PluginHandle? _handle;

    private NovelCoreFixture()
    {
    }

    /// <summary>临时 home 根目录。</summary>
    public string Root { get; private set; } = string.Empty;

    /// <summary>可信本地 owner 作用域。</summary>
    public NovelScope Scope { get; } = new(NovelScopeDefaults.LocalOwnerId, "longe.novel/production-tests");

    /// <summary>另一个 owner（隔离测试用）。</summary>
    public NovelScope OtherScope { get; } = new("human:other", "longe.novel/production-tests");

    /// <summary>作者（Human）。</summary>
    public NovelActor Author => new(NovelActorKind.Human, Scope.OwnerId);

    /// <summary>Agent 操作者（不能替作者拍板）。</summary>
    public NovelActor Agent => new(NovelActorKind.Agent, "session:agent-1");

    /// <summary>后台任务操作者。</summary>
    public NovelActor TaskActor => new(NovelActorKind.Task, "task:durable-1");

    /// <summary>真实 core 存储。</summary>
    public INovelStore Store { get; private set; } = null!;

    /// <summary>创建并挂载 fixture。</summary>
    public static async Task<NovelCoreFixture> CreateAsync()
    {
        var fixture = new NovelCoreFixture();
        await fixture.InitializeAsync();
        return fixture;
    }

    private async Task InitializeAsync()
    {
        Root = Path.Combine(
            Path.GetTempPath(), "longe-novel-production-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        _handle = _context.Plugin(
            new NovelCorePlugin(), new NovelCoreOptions { Root = Path.Combine(Root, "novels") });
        await _handle.Completion;
        Store = _context.Require<INovelStore>();
    }

    /// <summary>创建空书（N06 的“从零开书”起点：只有书壳，没有任何设定文档）。</summary>
    public async Task<NovelBookView> CreateEmptyBookAsync(
        string title = "空书", string requestId = "open-book-1")
        => await Store.CreateBookAsync(
            new NovelCreateBookRequest(requestId, title), Scope, Author);

    /// <summary>作者编辑/新建一个文档块（模拟作者改设定、改前文）。</summary>
    public async Task<NovelCommitReceipt> AuthorEditAsync(
        string bookId, string branchId, string documentId, string blockId, string text,
        NovelDocumentKind kind = NovelDocumentKind.Outline, string requestId = "")
    {
        var document = await Store.GetDocumentAsync(
            new NovelDocumentQuery(bookId, branchId, documentId), Scope, Author);
        var change = document is null
            ? new NovelChange(
                NovelChangeKind.CreateDocument,
                DocumentId: documentId,
                DocumentKind: kind,
                Title: documentId,
                ExpectedRevision: 0,
                InitialBlocks: [new NovelBlock(blockId, text, NovelBlockOwnership.Author)])
            : new NovelChange(
                NovelChangeKind.PatchBlocks,
                DocumentId: documentId,
                ExpectedRevision: document.Revision,
                BlockPatches:
                [
                    new NovelBlockPatch(blockId, NovelBlockPatchKind.Upsert, text,
                        Ownership: NovelBlockOwnership.Author),
                ]);
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                string.IsNullOrEmpty(requestId)
                    ? $"author-{bookId}-{documentId}-{Guid.NewGuid():N}"
                    : requestId,
                new NovelReadSet(
                    document is null ? [] : [new NovelDocumentRef(documentId, document.Revision)]),
                new NovelWriteScope(
                    bookId, branchId, [documentId],
                    [document is null ? NovelWriteOperation.CreateDocument : NovelWriteOperation.EditBlocks]),
                [change],
                Message: "author edit"),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
        return result.Receipt!;
    }

    /// <summary>
    /// 备好一批可直接批准的输入：作者写总纲 + 创作契约，并把 AuthorIntent 基线钉到契约文档
    /// （Human-only 操作，与 provider 的 DecideDirection 同语义）。
    /// </summary>
    public async Task<(long PlanRevision, long ContractRevision)> SeedApprovedPlanAsync(
        string bookId, string branchId = "main", string planText = "第一章：归乡")
    {
        var plan = await AuthorEditAsync(
            bookId, branchId, "volume-outline", "plan", planText,
            NovelDocumentKind.Outline, $"seed-plan-{bookId}");
        var contract = await AuthorEditAsync(
            bookId, branchId, "creative-contract", "clauses", "不使用：系统流",
            NovelDocumentKind.Custom, $"seed-contract-{bookId}");
        var snapshot = await SnapshotAsync(bookId, branchId);
        var baseline = await Store.CommitAsync(
            new NovelCommitRequest(
                $"seed-intent-{bookId}",
                new NovelReadSet([new NovelDocumentRef("creative-contract", contract.DocumentRevisions["creative-contract"])]),
                new NovelWriteScope(bookId, branchId, [], [NovelWriteOperation.UpdateAuthorIntent]),
                [],
                BaseSnapshot: snapshot,
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Intent: new NovelDocumentRef(
                        "creative-contract", contract.DocumentRevisions["creative-contract"]),
                    ExpectedIntent: snapshot.IntentRevision)),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, baseline.Status);
        return (plan.DocumentRevisions["volume-outline"], contract.DocumentRevisions["creative-contract"]);
    }

    /// <summary>读快照（测试断言用）。</summary>
    public async Task<NovelSnapshot> SnapshotAsync(string bookId, string branchId = "main")
        => await Store.GetSnapshotAsync(bookId, branchId, Scope, Author)
            ?? throw new InvalidOperationException($"book {bookId}/{branchId} not found");

    /// <summary>读文档文本。</summary>
    public async Task<string?> DocumentTextAsync(
        string bookId, string documentId, string branchId = "main")
    {
        var document = await Store.GetDocumentAsync(
            new NovelDocumentQuery(bookId, branchId, documentId), Scope, Author);
        return document is null ? null : string.Join("\n", document.Blocks.Select(block => block.Text));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // 插件句柄随 Context scope 回收（注册即回收），无需单独 Dispose。
        await _context.DisposeAsync();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
