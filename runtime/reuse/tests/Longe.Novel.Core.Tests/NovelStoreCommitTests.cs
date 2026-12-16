using Longe.Novel.Core;

namespace Longe.Novel.Core.Tests;

public sealed class NovelStoreCommitTests : NovelStoreTestBase
{
    [Fact]
    public async Task CreateBook_ReadsSnapshotDocumentsAndStructure()
    {
        var book = await OpenBookAsync();

        Assert.Equal("雪落长街", book.Title);
        Assert.Equal("main", book.DefaultBranchId);
        Assert.True(book.Branches.Single().IsDefault);

        var snapshot = await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author);
        Assert.NotNull(snapshot);
        Assert.Equal(1, snapshot!.Revision);
        Assert.Equal(1, snapshot.DocumentRevisions["outline"]);
        Assert.Equal(2, snapshot.Structure.Count);

        var outline = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author);
        Assert.NotNull(outline);
        Assert.Equal("第一章：归乡", outline!.Blocks.Single().Text);
        Assert.Equal(NovelBlockOwnership.Author, outline.Blocks.Single().Ownership);
    }

    [Fact]
    public async Task Commit_CreateAndUpdate_HasMonotonicRevisionsAndHistory()
    {
        var book = await OpenBookAsync();
        var created = await Store.CommitAsync(
            WithBook(CreateChapterRequest(), book.BookId, "main"), Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, created.Status);
        Assert.Equal(2, created.Receipt!.Revision); // create book 的 branch revision = 1，提交后 2
        Assert.Equal(1, created.Receipt.DocumentRevisions["ch1"]);

        var document = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author);
        Assert.Equal(1, document!.Revision);

        var updated = await Store.CommitAsync(
            new NovelCommitRequest(
                "u-1",
                new NovelReadSet([new NovelDocumentRef("ch1", document.Revision)]),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        ExpectedRevision: document.Revision,
                        BlockPatches: [new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "正文第二段")]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, updated.Status);
        Assert.Equal(2, updated.Receipt!.DocumentRevisions["ch1"]);

        var history = await Store.GetHistoryAsync(book.BookId, "main", "ch1", Scope, Author);
        Assert.Equal(2, history.Count);
        Assert.Equal(2, history[0].Revision);
        Assert.Contains("c1", history[0].ChangedBlockIds);

        var stale = await Store.CommitAsync(
            new NovelCommitRequest(
                "u-2",
                new NovelReadSet([new NovelDocumentRef("ch1", document.Revision)]),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        ExpectedRevision: document.Revision,
                        BlockPatches: [new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "过期改写")]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Conflict, stale.Status);
        Assert.Equal(NovelErrorCodes.ReadSetChanged, stale.Conflict!.Code);

        var current = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author);
        Assert.Equal("正文第二段", current!.Blocks.Single().Text);
    }

    [Fact]
    public async Task Commit_SameRequestId_ReplaysReceiptAndRejectsDifferentPayload()
    {
        var book = await OpenBookAsync();
        var request = WithBook(CreateChapterRequest("ch1", "idem-1"), book.BookId, "main");
        var first = await Store.CommitAsync(request, Scope, Author);
        var replay = await Store.CommitAsync(request, Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, replay.Status);
        Assert.True(replay.Receipt!.Replayed);
        Assert.Equal(first.Receipt!.TransactionId, replay.Receipt.TransactionId);

        var conflict = await Store.CommitAsync(
            request with { Message = "不同载荷" }, Scope, Author);
        Assert.Equal(NovelCommitStatus.Conflict, conflict.Status);
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Conflict!.Code);
    }

    [Fact]
    public async Task Commit_UnknownDependency_ConservativeConflict()
    {
        var book = await OpenBookAsync();
        await Store.CommitAsync(WithBook(CreateChapterRequest(), book.BookId, "main"), Scope, Author);
        var snapshot = await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author);

        // 无关文档（ch1）在基线之后被写入；Complete=false 时写范围外变化保守冲突。
        await Store.CommitAsync(
            new NovelCommitRequest(
                "u-1",
                new NovelReadSet([new NovelDocumentRef("ch1", 1)]),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        ExpectedRevision: 1,
                        BlockPatches: [new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "无关更新")]),
                ]),
            Scope,
            Author);

        var outline = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author);
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                "u-2",
                new NovelReadSet([new NovelDocumentRef("outline", outline!.Revision)], Complete: false),
                new NovelWriteScope(book.BookId, "main", ["outline"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "outline",
                        ExpectedRevision: outline.Revision,
                        BlockPatches: [new NovelBlockPatch("ob1", NovelBlockPatchKind.Upsert, "忽略已变设定的改写")]),
                ],
                BaseSnapshot: snapshot),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Conflict, result.Status);
        Assert.Equal(NovelErrorCodes.ReadSetChanged, result.Conflict!.Code);
    }

    [Fact]
    public async Task Commit_BlockCas_UsesOriginalVersionsForAllPatchKinds()
    {
        var book = await OpenBookAsync();
        var document = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author);

        // 先把块真正锁上，构造「原先锁定」起点。
        var locked = await Store.CommitAsync(
            new NovelCommitRequest(
                "lock-pre",
                new NovelReadSet([new NovelDocumentRef("outline", document!.Revision)]),
                new NovelWriteScope(book.BookId, "main", ["outline"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "outline",
                        ExpectedRevision: document.Revision,
                        BlockPatches: [new NovelBlockPatch("ob1", NovelBlockPatchKind.SetLocked, Locked: true)]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, locked.Status);

        // unlock → upsert → lock 三个 patch 都引用同一原始块版本（2），不互相冲突。
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                "multi-1",
                new NovelReadSet([new NovelDocumentRef("outline", 2)]),
                new NovelWriteScope(book.BookId, "main", ["outline"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "outline",
                        ExpectedRevision: 2,
                        BlockPatches:
                        [
                            new NovelBlockPatch("ob1", NovelBlockPatchKind.SetLocked, Locked: false, ExpectedVersion: 2),
                            new NovelBlockPatch("ob1", NovelBlockPatchKind.Upsert, "作者改写", ExpectedVersion: 2),
                            new NovelBlockPatch("ob1", NovelBlockPatchKind.SetLocked, Locked: true, ExpectedVersion: 2),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);

        // Delete 携带过期块版本（当前块版本 3）必须冲突，而不是成功。
        var stale = await Store.CommitAsync(
            new NovelCommitRequest(
                "del-1",
                new NovelReadSet([new NovelDocumentRef("outline", 3)]),
                new NovelWriteScope(book.BookId, "main", ["outline"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "outline",
                        ExpectedRevision: 3,
                        BlockPatches: [new NovelBlockPatch("ob1", NovelBlockPatchKind.Delete, ExpectedVersion: 2)]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Conflict, stale.Status);
    }

    [Fact]
    public async Task Commit_DuplicateTargets_Rejected()
    {
        var book = await OpenBookAsync();
        var request = new NovelCommitRequest(
            "dup-1",
            new NovelReadSet([], Complete: true),
            new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.CreateDocument]),
            [
                new NovelChange(NovelChangeKind.CreateDocument, "ch1", NovelDocumentKind.Manuscript, "第一章"),
                new NovelChange(NovelChangeKind.CreateDocument, "ch1", NovelDocumentKind.Manuscript, "又一章"),
            ]);
        var error = await Assert.ThrowsAsync<NovelException>(() => Store.CommitAsync(request, Scope, Author).AsTask());
        Assert.Equal(NovelErrorCodes.InvalidRequest, error.Failure.Code);
    }

    [Fact]
    public async Task AppendRecords_CasAndPersistence()
    {
        var book = await OpenBookAsync();
        var result = await Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "rec-1",
                book.BookId,
                "main",
                [new NovelRecordChange("continuity.changeset", "batch-xxx:state:00000001", "{\"state\":1}")]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
        Assert.Equal(1, result.Receipt!.RecordRevisions["continuity.changeset\u001fbatch-xxx:state:00000001"]);

        var record = await Store.GetRecordAsync(
            book.BookId, "main", "continuity.changeset", "batch-xxx:state:00000001", Scope, Author);
        Assert.Equal("{\"state\":1}", record!.BodyJson);

        var stale = await Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "rec-2",
                book.BookId,
                "main",
                [new NovelRecordChange("continuity.changeset", "batch-xxx:state:00000001", "{\"state\":2}", ExpectedRevision: 99)]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Conflict, stale.Status);

        await using var reopened = NewStore();
        reopened.Startup();
        var afterRestart = await reopened.GetRecordAsync(
            book.BookId, "main", "continuity.changeset", "batch-xxx:state:00000001", Scope, Author);
        Assert.Equal("{\"state\":1}", afterRestart!.BodyJson);
    }

    [Fact]
    public async Task ScopeIsolation_OtherOwnerSeesNothing()
    {
        var book = await OpenBookAsync();
        Assert.Null(await Store.GetBookAsync(book.BookId, OtherScope, new NovelActor(NovelActorKind.Human, "human:other")));
        Assert.Empty(await Store.ListBooksAsync(OtherScope, new NovelActor(NovelActorKind.Human, "human:other")));
    }

    [Fact]
    public async Task InvalidActor_RejectedOnReadAndWrite()
    {
        var book = await OpenBookAsync();
        await Assert.ThrowsAsync<NovelException>(() =>
            Store.GetBookAsync(book.BookId, Scope, new NovelActor(NovelActorKind.Agent, "session:")).AsTask());
        await Assert.ThrowsAsync<NovelException>(() =>
            Store.GetBookAsync(book.BookId, Scope, new NovelActor((NovelActorKind)99, "huh")).AsTask());
        await Assert.ThrowsAsync<NovelException>(() =>
            Store.CommitAsync(
                WithBook(CreateChapterRequest("ch1", "bad-actor"), book.BookId, "main"),
                Scope,
                new NovelActor(NovelActorKind.Task, "task:")).AsTask());
    }

    [Fact]
    public async Task Commit_PersistsSourceTaskIdInRevisionMetadataAcrossRestartAndHistory()
    {
        var book = await OpenBookAsync();
        var agents = new NovelActor(NovelActorKind.Agent, "session:s-1");
        var created = await Store.CommitAsync(
            new NovelCommitRequest(
                "agent-create",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        InitialBlocks: [Block("c1", "正文", NovelBlockOwnership.AiManaged)]),
                ],
                SourceTaskId: "task:derive-1"),
            Scope,
            agents);
        Assert.Equal(NovelCommitStatus.Committed, created.Status);

        var current = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        Assert.Equal("task:derive-1", current.SourceTaskId);
        var history = (await Store.GetHistoryAsync(book.BookId, "main", "ch1", Scope, Author))!;
        Assert.Equal("task:derive-1", history.Single().SourceTaskId);

        // 再改一次（无来源任务）：新修订的 SourceTaskId 为 null，但旧修订的历史仍然带着它。
        var update = await Store.CommitAsync(
            new NovelCommitRequest(
                "agent-update",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "正文二稿", ExpectedVersion: current.BlockVersions["c1"]),
                        ]),
                ]),
            Scope,
            agents);
        Assert.Equal(NovelCommitStatus.Committed, update.Status);

        var atRevision1 = (await Store.GetDocumentAsync(
            new NovelDocumentQuery(book.BookId, "main", "ch1", 1), Scope, Author))!;
        Assert.Equal("task:derive-1", atRevision1.SourceTaskId);
        var atRevision2 = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        Assert.Null(atRevision2.SourceTaskId);

        // 跨重启：来源任务来自不可变修订元数据，不是仅内存/通知事件。
        await using var reopened = NewStore();
        reopened.Startup();
        var reopenedRevision1 = (await reopened.GetDocumentAsync(
            new NovelDocumentQuery(book.BookId, "main", "ch1", 1), Scope, Author))!;
        Assert.Equal("task:derive-1", reopenedRevision1.SourceTaskId);
        var reopenedHistory = (await reopened.GetHistoryAsync(book.BookId, "main", "ch1", Scope, Author))!;
        Assert.Contains(reopenedHistory, h => h.Revision == 1 && h.SourceTaskId == "task:derive-1");
    }
}
