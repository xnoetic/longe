using Cordis;
using Longe.Novel.Core;
using Longe.Novel.Export;
using Longe.Novel.Export.Local;
using Longe.Novel.Production;
using Longe.Novel.Review;
using LongePlugins.NovelCore;

namespace Longe.Novel.Export.Tests;

/// <summary>
/// 真实 core 权威 fixture（novel-core 插件 + 临时 home）+ 章节种子与导出服务构造。
/// </summary>
public sealed class ExportFixture : IAsyncDisposable
{
    private readonly Cordis.Context _context = new();
    private readonly string _home;

    private ExportFixture(string home, string? exportRoot)
    {
        _home = home;
        ExportRoot = exportRoot ?? Path.Combine(home, "exports");
    }

    /// <summary>临时 home。</summary>
    public string Home => _home;

    /// <summary>导出根目录。</summary>
    public string ExportRoot { get; }

    /// <summary>可信作用域。</summary>
    public NovelScope Scope { get; } = new(NovelScopeDefaults.LocalOwnerId, "longe.novel/export-tests");

    /// <summary>另一个 owner。</summary>
    public NovelScope OtherScope { get; } = new("human:other", "longe.novel/export-tests");

    /// <summary>作者。</summary>
    public NovelActor Author => new(NovelActorKind.Human, Scope.OwnerId);

    /// <summary>core 存储。</summary>
    public INovelStore Store { get; private set; } = null!;

    /// <summary>调用者。</summary>
    public NovelCaller Caller => new(Scope, Author);

    /// <summary>创建 fixture；<paramref name="sharedExportRoot"/> 用于模拟「产物已发布、回执未落盘」的崩溃窗口。</summary>
    public static async Task<ExportFixture> CreateAsync(string? sharedExportRoot = null)
    {
        var home = Path.Combine(
            Path.GetTempPath(), "longe-novel-export-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        var fixture = new ExportFixture(home, sharedExportRoot);
        var handle = fixture._context.Plugin(
            new NovelCorePlugin(), new NovelCoreOptions { Root = Path.Combine(home, "novels") });
        await handle.Completion;
        fixture.Store = fixture._context.Require<INovelStore>();
        return fixture;
    }

    /// <summary>导出服务（owner-only 根）。</summary>
    public NovelExportService CreateService() => new(Store, ExportRoot);

    /// <summary>创建书并写入两章正文 + 冻结结构（可指定 bookId 与章节文本）。</summary>
    public async Task<string> SeedBookAsync(
        string title = "雪落长街",
        string? bookId = null,
        (string Title, string Text)[]? chapters = null)
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest("open-1", title, BookId: bookId), Scope, Author);
        if (chapters is { Length: > 0 })
        {
            await WriterChaptersAsync(book.BookId, chapters);
            return book.BookId;
        }

        await WriterChaptersAsync(book.BookId, ("第一章", "雪落长街，第一具尸首不是活人送来的。"), ("第二章", "账册上的名字被人划掉。"));
        return book.BookId;
    }

    /// <summary>以作者身份写入章节正文与结构（顺序由调用方给出）。</summary>
    public async Task WriterChaptersAsync(string bookId, params (string Title, string Text)[] chapters)
    {
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");
        var changes = new List<NovelChange>();
        var documents = new List<string>();
        for (var index = 0; index < chapters.Length; index++)
        {
            var documentId = $"chapter-{index + 1:D4}";
            documents.Add(documentId);
            changes.Add(new NovelChange(
                NovelChangeKind.CreateDocument,
                DocumentId: documentId,
                DocumentKind: NovelDocumentKind.Manuscript,
                Title: chapters[index].Title,
                ExpectedRevision: 0,
                InitialBlocks: [new NovelBlock("body", chapters[index].Text)]));
            changes.Add(new NovelChange(
                NovelChangeKind.EditStructure,
                Structure: new NovelStructureEdit(
                    $"chapter-node-{index + 1:D4}",
                    NovelStructureEditKind.Upsert,
                    NovelStructureNodeKind.Chapter,
                    ParentId: null,
                    OrderKey: (index + 1).ToString("D6"),
                    Title: chapters[index].Title,
                    DocumentId: documentId)));
        }

        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                $"seed-chapters-{Guid.NewGuid():N}",
                new NovelReadSet([]),
                new NovelWriteScope(
                    bookId, "main", documents,
                    [NovelWriteOperation.CreateDocument, NovelWriteOperation.ChangeStructure]),
                changes,
                BaseSnapshot: snapshot),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    /// <summary>写入一份不属于章节结构的文档（秘密设定/未来分支），导出不得包含它。</summary>
    public async Task AddNonChapterDocumentAsync(string bookId, string documentId, string title, string text)
    {
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                $"seed-side-document-{documentId}",
                new NovelReadSet([]),
                new NovelWriteScope(bookId, "main", [documentId], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        DocumentId: documentId,
                        DocumentKind: NovelDocumentKind.Custom,
                        Title: title,
                        ExpectedRevision: 0,
                        InitialBlocks: [new NovelBlock("body", text)]),
                ],
                BaseSnapshot: snapshot),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    /// <summary>
    /// 写入一条「新版审校 provider」形状的报告记录：带实际完成的检查种类与基线依赖。
    /// 旧版 provider 产出的报告没有 CheckedKinds，导出侧必须按「未审」处理——本 helper 用于
    /// 构造「确实做过规则+语义+占位检查」的覆盖证据。
    /// </summary>
    public async Task AppendReviewReportAsync(
        string bookId,
        string reportId,
        IReadOnlyList<string> scannedDocumentIds,
        IReadOnlyList<string> checkedKinds,
        IReadOnlyList<Finding>? findings = null)
    {
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");
        var readSet = scannedDocumentIds
            .Select(documentId => new NovelDocumentRef(
                documentId, snapshot.DocumentRevisions.GetValueOrDefault(documentId)))
            .ToArray();
        var report = new ReviewReport(
            reportId,
            snapshot,
            scannedDocumentIds,
            [],
            readSet,
            findings ?? [],
            $"已检查 {string.Join('/', checkedKinds)}",
            [],
            "rules-1",
            checkedKinds.Contains(ReviewCheckKinds.Semantic, StringComparer.Ordinal) ? "test-model" : null,
            checkedKinds.Contains(ReviewCheckKinds.Semantic, StringComparer.Ordinal) ? 1 : 0,
            checkedKinds,
            new NovelBaselineDependency(snapshot.CanonRevision, snapshot.IntentRevision));
        var body = System.Text.Json.JsonSerializer.Serialize(
            new { requestId = reportId, fingerprint = "test", report },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var appended = await Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"{reportId}:report", bookId, "main",
                [new NovelRecordChange(NovelReviewRecordKinds.Report, reportId, body, CreateOnly: true)]),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, appended.Status);
    }

    /// <summary>
    /// 写入一条**旧版 provider** 形状的报告记录：没有 CheckedKinds / Baselines 字段。
    /// 导出侧必须按「未审」处理（不能因为字段缺省就当通过），这里只用于这个回归。
    /// </summary>
    public async Task AppendLegacyReviewReportAsync(
        string bookId, string reportId, IReadOnlyList<string> scannedDocumentIds)
    {
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");
        var report = new ReviewReport(
            reportId,
            snapshot,
            scannedDocumentIds,
            [],
            scannedDocumentIds
                .Select(documentId => new NovelDocumentRef(
                    documentId, snapshot.DocumentRevisions.GetValueOrDefault(documentId)))
                .ToArray(),
            [],
            "旧版覆盖摘要",
            [],
            "rules-0",
            null,
            0);
        var body = System.Text.Json.JsonSerializer.Serialize(
            new { requestId = reportId, fingerprint = "test", report },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var appended = await Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"{reportId}:report", bookId, "main",
                [new NovelRecordChange(NovelReviewRecordKinds.Report, reportId, body, CreateOnly: true)]),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, appended.Status);
    }

    /// <summary>写入一章 manuscript 文档（可为空正文，用于空章/占位检查）。</summary>
    public async Task AddManuscriptChapterAsync(
        string bookId, string documentId, string title, string orderKey, string text)
    {
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                $"seed-manuscript-{documentId}",
                new NovelReadSet([]),
                new NovelWriteScope(
                    bookId, "main", [documentId],
                    [NovelWriteOperation.CreateDocument, NovelWriteOperation.ChangeStructure]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        DocumentId: documentId,
                        DocumentKind: NovelDocumentKind.Manuscript,
                        Title: title,
                        ExpectedRevision: 0,
                        InitialBlocks: text.Length == 0 ? [] : [new NovelBlock("body", text)]),
                    new NovelChange(
                        NovelChangeKind.EditStructure,
                        Structure: new NovelStructureEdit(
                            $"node-{documentId}", NovelStructureEditKind.Upsert,
                            NovelStructureNodeKind.Chapter, ParentId: null,
                            OrderKey: orderKey, Title: title, DocumentId: documentId)),
                ],
                BaseSnapshot: snapshot),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    /// <summary>设置活动基线（Intent/Canon），模拟另一客户端/工具推进基线引用。</summary>
    public async Task SetBaselinesAsync(string bookId, string? intentDocumentId, string? canonDocumentId)
    {
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");
        var intent = intentDocumentId is null
            ? null
            : await Store.GetDocumentAsync(
                new NovelDocumentQuery(bookId, "main", intentDocumentId), Scope, Author);
        var canon = canonDocumentId is null
            ? null
            : await Store.GetDocumentAsync(
                new NovelDocumentQuery(bookId, "main", canonDocumentId), Scope, Author);
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                $"set-baselines-{Guid.NewGuid():N}",
                new NovelReadSet([]),
                new NovelWriteScope(
                    bookId, "main",
                    new[] { intentDocumentId, canonDocumentId }
                        .Where(id => id is not null)
                        .Select(id => id!)
                        .ToArray(),
                    [NovelWriteOperation.UpdateAuthorIntent, NovelWriteOperation.UpdateCanonBaseline]),
                Array.Empty<NovelChange>(),
                BaseSnapshot: snapshot,
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Canon: canon is null ? null : new NovelDocumentRef(canonDocumentId!, canon.Revision),
                    Intent: intent is null ? null : new NovelDocumentRef(intentDocumentId!, intent.Revision),
                    ExpectedCanon: snapshot.CanonRevision,
                    ExpectedIntent: snapshot.IntentRevision)),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    /// <summary>作者重排章节顺序（只改冻结结构，正文不动）。</summary>
    public async Task ReorderChaptersAsync(string bookId, params (string DocumentId, string Title)[] chapters)
    {
        var snapshot = await Store.GetSnapshotAsync(bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book not found");
        var changes = new List<NovelChange>();
        for (var index = 0; index < chapters.Length; index++)
        {
            changes.Add(new NovelChange(
                NovelChangeKind.EditStructure,
                Structure: new NovelStructureEdit(
                    $"chapter-node-{index + 1:D4}",
                    NovelStructureEditKind.Upsert,
                    NovelStructureNodeKind.Chapter,
                    ParentId: null,
                    OrderKey: (index + 1).ToString("D6"),
                    Title: chapters[index].Title,
                    DocumentId: chapters[index].DocumentId)));
        }

        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                $"reorder-chapters-{Guid.NewGuid():N}",
                new NovelReadSet([]),
                new NovelWriteScope(bookId, "main", [], [NovelWriteOperation.ChangeStructure]),
                changes,
                BaseSnapshot: snapshot),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    /// <summary>作者改写某一章（快照后改稿用）。</summary>
    public async Task EditChapterAsync(string bookId, string documentId, string text, string requestId)
    {
        var document = await Store.GetDocumentAsync(
            new NovelDocumentQuery(bookId, "main", documentId), Scope, Author)
            ?? throw new InvalidOperationException($"document {documentId} not found");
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
                            new NovelBlockPatch(
                                document.Blocks[0].BlockId, NovelBlockPatchKind.Upsert, text,
                                Ownership: NovelBlockOwnership.Author),
                        ]),
                ]),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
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

/// <summary>确定性审校模型：只按队列返回预置 JSON（不产生付费调用）。</summary>
public sealed class ReviewScriptedModel : INovelGenerationModel
{
    private readonly Queue<string> _replies = new();

    /// <summary>调用次数。</summary>
    public int Calls { get; private set; }

    /// <summary>队列一条回复。</summary>
    public ReviewScriptedModel Reply(string json)
    {
        _replies.Enqueue(json);
        return this;
    }

    /// <inheritdoc />
    public ValueTask<string> GenerateAsync(
        NovelGenerationRequest request, CancellationToken cancellation = default)
    {
        Calls++;
        return ValueTask.FromResult(_replies.Count > 0 ? _replies.Dequeue() : "[]");
    }
}
