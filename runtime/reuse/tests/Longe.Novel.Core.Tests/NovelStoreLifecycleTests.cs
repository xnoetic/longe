using Longe.Novel.Core;
using LongePlugins.NovelCore;

namespace Longe.Novel.Core.Tests;

public sealed class NovelStoreLifecycleTests : NovelStoreTestBase
{
    [Fact]
    public async Task Restart_PreservesDocumentsHistoryAndOutbox()
    {
        var book = await OpenBookAsync();
        await Store.CommitAsync(WithBook(CreateChapterRequest(), book.BookId, "main"), Scope, Author);

        await using var reopened = NewStore();
        reopened.Startup();
        var document = await reopened.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author);
        Assert.NotNull(document);
        Assert.Equal("正文第一段", document!.Blocks.Single().Text);

        var history = await reopened.GetHistoryAsync(book.BookId, "main", "ch1", Scope, Author);
        Assert.Single(history);

        var events = await reopened.ReadOutboxAsync(new NovelOutboxQuery(book.BookId, "main", 0, 100), Scope, Author);
        Assert.Contains(events, e => e.Kind == NovelOutboxEventKind.DocumentCommitted && e.Document!.DocumentId == "ch1");
        Assert.Contains(events, e => e.Kind == NovelOutboxEventKind.BookCreated);
    }

    [Fact]
    public async Task FaultAfterCommitPoint_ReplaysReceiptAndCommitsOnce()
    {
        var book = await OpenBookAsync();
        var thrown = 0;
        var hooks = new NovelStoreTestHooks
        {
            AfterCommitPoint = (_, type) =>
            {
                if (type == "commit" && Interlocked.Increment(ref thrown) == 1)
                {
                    throw new InvalidOperationException("inject-after-commit");
                }
            },
        };
        await using var faulty = new LocalNovelStore(Path.Combine(Root, "novels"), hooks);
        faulty.Startup();

        var request = WithBook(CreateChapterRequest("ch1", "fault-1"), book.BookId, "main");
        await Assert.ThrowsAsync<InvalidOperationException>(() => faulty.CommitAsync(request, Scope, Author).AsTask());

        var replay = await faulty.CommitAsync(request, Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, replay.Status);
        Assert.True(replay.Receipt!.Replayed);

        var history = await faulty.GetHistoryAsync(book.BookId, "main", "ch1", Scope, Author);
        Assert.Single(history);

        await using var reopened = NewStore();
        reopened.Startup();
        var persisted = await reopened.GetHistoryAsync(book.BookId, "main", "ch1", Scope, Author);
        Assert.Single(persisted);
    }

    /// <summary>
    /// N01 故障注入：提交链路（取租约 → 写内容/记录文件 → 追加 journal 提交点 → 内存 ApplyRecord）
    /// 每个阶段崩溃都不得留下写一半的 head、丢失 outbox 或产生第二份修订。提交点之前崩溃
    /// ⇒ 提交对读者不可见；提交点之后崩溃 ⇒ 记录已落盘但内存落后，靠 journal 重建。两种情况
    /// 重试都只能得到一份修订，第三次同载荷调用必须重放同一回执。
    /// </summary>
    [Theory]
    [InlineData("before-lease")]
    [InlineData("before-commit-point")]
    [InlineData("before-journal-append")]
    [InlineData("before-journal-flush")]
    [InlineData("after-journal-flush")]
    [InlineData("after-commit-point")]
    public async Task CrashAtEveryCommitStage_LeavesNoHalfStateAndCommitsExactlyOnce(string stage)
    {
        var book = await OpenBookAsync();
        var thrown = 0;
        void Inject(string type)
        {
            if (type == "commit" && Interlocked.Increment(ref thrown) == 1)
            {
                throw new InvalidOperationException($"inject-{stage}");
            }
        }

        var hooks = new NovelStoreTestHooks
        {
            BeforeLease = stage == "before-lease" ? _ => Inject("commit") : null,
            BeforeCommitPoint = stage == "before-commit-point" ? (_, type) => Inject(type) : null,
            BeforeJournalAppend = stage == "before-journal-append" ? (_, type) => Inject(type) : null,
            BeforeJournalFlush = stage == "before-journal-flush" ? (_, type) => Inject(type) : null,
            AfterJournalFlush = stage == "after-journal-flush" ? (_, type) => Inject(type) : null,
            AfterCommitPoint = stage == "after-commit-point" ? (_, type) => Inject(type) : null,
        };

        var request = WithBook(CreateChapterRequest("ch1", $"fault-{stage}"), book.BookId, "main");
        await using (var faulty = new LocalNovelStore(Path.Combine(Root, "novels"), hooks))
        {
            faulty.Startup();
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => faulty.CommitAsync(request, Scope, Author).AsTask());
        }

        await using var reopened = NewStore();
        reopened.Startup();
        var beforeRetry = await reopened.GetHistoryAsync(book.BookId, "main", "ch1", Scope, Author);
        Assert.True(beforeRetry.Count <= 1, $"{stage} 崩溃后出现了 {beforeRetry.Count} 份修订");

        var retry = await reopened.CommitAsync(request, Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, retry.Status);
        Assert.NotNull(retry.Receipt);
        // 提交点之后崩溃：记录已落盘 ⇒ 重试必须重放原回执，而不是再写一份。
        if (beforeRetry.Count == 1)
        {
            Assert.True(retry.Receipt!.Replayed, $"{stage} 已落盘的提交没有被识别为重放");
            Assert.Equal(beforeRetry[0].Revision, retry.Receipt.DocumentRevisions["ch1"]);
        }

        var history = await reopened.GetHistoryAsync(book.BookId, "main", "ch1", Scope, Author);
        var revision = Assert.Single(history);
        // receipt.Revision 是分支修订号；文档修订号在 DocumentRevisions 里。
        Assert.Equal(revision.Revision, retry.Receipt!.DocumentRevisions["ch1"]);
        Assert.True(revision.Revision >= 1);
        Assert.Equal(["c1"], revision.ChangedBlockIds);

        // 再来一次同载荷：必须重放同一事务，修订数不变。
        var replay = await reopened.CommitAsync(request, Scope, Author);
        Assert.True(replay.Receipt!.Replayed);
        Assert.Equal(retry.Receipt.Revision, replay.Receipt.Revision);
        Assert.Single(await reopened.GetHistoryAsync(book.BookId, "main", "ch1", Scope, Author));

        // outbox 只有一条 DocumentCommitted，正文内容完整。
        var events = await reopened.ReadOutboxAsync(
            new NovelOutboxQuery(book.BookId, "main", 0, 100), Scope, Author);
        Assert.Single(events, e => e.Kind == NovelOutboxEventKind.DocumentCommitted && e.Document!.DocumentId == "ch1");
        var document = await reopened.GetDocumentAsync(
            new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author);
        Assert.Equal("正文第一段", document!.Blocks.Single().Text);
    }

    [Fact]
    public async Task AuthorProtection_AgentNeedsGrantAndLockedNeedsLockGrant()
    {
        var book = await OpenBookAsync();
        var outline = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author);

        NovelCommitRequest EditRequest(string requestId, NovelEditGrant? grant)
            => new(
                requestId,
                new NovelReadSet([new NovelDocumentRef("outline", outline!.Revision)]),
                new NovelWriteScope(book.BookId, "main", ["outline"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "outline",
                        ExpectedRevision: outline!.Revision,
                        BlockPatches: [new NovelBlockPatch("ob1", NovelBlockPatchKind.Upsert, "agent 改写")]),
                ],
                EditGrant: grant);

        var denied = await Store.CommitAsync(EditRequest("ap-1", null), Scope, Agent);
        Assert.Equal(NovelCommitStatus.ScopeDenied, denied.Status);
        Assert.Equal(NovelErrorCodes.OwnershipDenied, denied.Denied!.Code);

        var allowed = await Store.CommitAsync(
            EditRequest("ap-2", new NovelEditGrant(AuthorBlockEdit: true)), Scope, Agent);
        Assert.Equal(NovelCommitStatus.Committed, allowed.Status);
        var afterGrant = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author);
        Assert.Equal(NovelBlockOwnership.Author, afterGrant!.Blocks.Single().Ownership); // ownership 不变

        // 作者锁块后，Agent 仅持作者块授权仍不能改锁定块。
        var lockResult = await Store.CommitAsync(
            new NovelCommitRequest(
                "lock-1",
                new NovelReadSet([new NovelDocumentRef("outline", afterGrant.Revision)]),
                new NovelWriteScope(book.BookId, "main", ["outline"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "outline",
                        ExpectedRevision: afterGrant.Revision,
                        BlockPatches: [new NovelBlockPatch("ob1", NovelBlockPatchKind.SetLocked, Locked: true)]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, lockResult.Status);

        var locked = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author);
        var lockedDenied = await Store.CommitAsync(
            new NovelCommitRequest(
                "ap-3",
                new NovelReadSet([new NovelDocumentRef("outline", locked!.Revision)]),
                new NovelWriteScope(book.BookId, "main", ["outline"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "outline",
                        ExpectedRevision: locked.Revision,
                        BlockPatches: [new NovelBlockPatch("ob1", NovelBlockPatchKind.Upsert, "又改")]),
                ],
                EditGrant: new NovelEditGrant(AuthorBlockEdit: true, LockedBlockEdit: false)),
            Scope,
            Agent);
        Assert.Equal(NovelCommitStatus.ScopeDenied, lockedDenied.Status);
        Assert.Equal(NovelErrorCodes.BlockLocked, lockedDenied.Denied!.Code);

        var unlockedOk = await Store.CommitAsync(
            new NovelCommitRequest(
                "ap-4",
                new NovelReadSet([new NovelDocumentRef("outline", locked.Revision)]),
                new NovelWriteScope(book.BookId, "main", ["outline"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "outline",
                        ExpectedRevision: locked.Revision,
                        BlockPatches: [new NovelBlockPatch("ob1", NovelBlockPatchKind.Upsert, "授权改写")]),
                ],
                EditGrant: new NovelEditGrant(AuthorBlockEdit: true, LockedBlockEdit: true)),
            Scope,
            Agent);
        Assert.Equal(NovelCommitStatus.Committed, unlockedOk.Status);
    }

    [Fact]
    public async Task Restore_UsesCommitGrantRulesAndPersistsHistory()
    {
        var book = await OpenBookAsync();
        var outline = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author);

        await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-1",
                new NovelReadSet([new NovelDocumentRef("outline", outline!.Revision)]),
                new NovelWriteScope(book.BookId, "main", ["outline"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "outline",
                        ExpectedRevision: outline.Revision,
                        BlockPatches: [new NovelBlockPatch("ob1", NovelBlockPatchKind.Upsert, "第一章：归乡（改）")]),
                ]),
            Scope,
            Author);
        var edited = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author);
        Assert.Equal(2, edited!.Revision);

        NovelRestoreRequest RestoreRequest(NovelEditGrant? grant, string requestId)
            => new(
                requestId,
                book.BookId,
                "main",
                new NovelReadSet([new NovelDocumentRef("outline", edited.Revision)]),
                new NovelWriteScope(book.BookId, "main", ["outline"], [NovelWriteOperation.EditBlocks]),
                [new NovelRestoreTarget("outline", 1, edited.Revision)],
                EditGrant: grant);

        var denied = await Store.RestoreAsync(RestoreRequest(null, "restore-1"), Scope, Agent);
        Assert.Equal(NovelCommitStatus.ScopeDenied, denied.Status);
        Assert.Equal(NovelErrorCodes.OwnershipDenied, denied.Denied!.Code);

        var allowed = await Store.RestoreAsync(
            RestoreRequest(new NovelEditGrant(AuthorBlockEdit: true), "restore-2"), Scope, Agent);
        Assert.Equal(NovelCommitStatus.Committed, allowed.Status);
        var restored = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author);
        Assert.Equal("第一章：归乡", restored!.Blocks.Single().Text);
        Assert.Equal(3, restored.Revision);
        Assert.Equal(1, restored.RestoredFromRevision);

        var history = await Store.GetHistoryAsync(book.BookId, "main", "outline", Scope, Author);
        Assert.Equal(3, history.Count);
    }

    [Fact]
    public async Task Branch_StrictlyCopiesSnapshotAndKeepsOldRevisionsReadableAfterRestart()
    {
        var book = await OpenBookAsync();
        await Store.CommitAsync(WithBook(CreateChapterRequest(), book.BookId, "main"), Scope, Author);
        var baseSnapshot = await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author);

        var chapter = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author);
        await Store.CommitAsync(
            new NovelCommitRequest(
                "main-edit",
                new NovelReadSet([new NovelDocumentRef("ch1", chapter!.Revision)]),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches: [new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "主线新稿")]),
                ]),
            Scope,
            Author);

        var branch = await Store.CreateBranchAsync(
            new NovelCreateBranchRequest("br-1", baseSnapshot!, "alt", "探索分支"), Scope, Author);
        Assert.Equal(baseSnapshot!.Revision, branch.Revision);
        Assert.False(branch.IsDefault);

        var forked = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "alt", "ch1"), Scope, Author);
        Assert.Equal("正文第一段", forked!.Blocks.Single().Text); // 严格用快照内容，不取主线新稿
        Assert.Equal(1, forked.Revision);

        await using var reopened = NewStore();
        reopened.Startup();
        var oldRevision = await reopened.GetDocumentAsync(
            new NovelDocumentQuery(book.BookId, "alt", "ch1", Revision: 1), Scope, Author);
        Assert.Equal("正文第一段", oldRevision!.Blocks.Single().Text);
        var history = await reopened.GetHistoryAsync(book.BookId, "alt", "ch1", Scope, Author);
        Assert.Single(history);

        // 分支提交不影响主线。
        await reopened.CommitAsync(
            new NovelCommitRequest(
                "alt-edit",
                new NovelReadSet([new NovelDocumentRef("ch1", oldRevision.Revision)]),
                new NovelWriteScope(book.BookId, "alt", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        ExpectedRevision: oldRevision.Revision,
                        BlockPatches: [new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "分支新稿")]),
                ],
                BaseSnapshot: await reopened.GetSnapshotAsync(book.BookId, "alt", Scope, Author)),
            Scope,
            Author);

        var main = await reopened.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author);
        Assert.Equal("主线新稿", main!.Blocks.Single().Text);
        var alt = await reopened.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "alt", "ch1"), Scope, Author);
        Assert.Equal("分支新稿", alt!.Blocks.Single().Text);
    }

    [Fact]
    public async Task Structure_EditCasCycleAndMissingParent()
    {
        var book = await OpenBookAsync();
        var snapshot = await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author);

        NovelCommitRequest StructureRequest(string requestId, NovelStructureEdit edit, NovelSnapshot basis)
            => new(
                requestId,
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", [], [NovelWriteOperation.ChangeStructure]),
                [new NovelChange(NovelChangeKind.EditStructure, Structure: edit)],
                BaseSnapshot: basis);

        var upsert = await Store.CommitAsync(
            StructureRequest(
                "st-1",
                new NovelStructureEdit("ch2", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Chapter, "vol1", "000001", "第二章"),
                snapshot!),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, upsert.Status);

        var stale = await Store.CommitAsync(
            StructureRequest(
                "st-2",
                new NovelStructureEdit("ch3", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Chapter, "vol1", "000002", "第三章"),
                snapshot!),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Conflict, stale.Status);
        Assert.Equal(NovelErrorCodes.StaleRevision, stale.Conflict!.Code);

        var snapshot2 = await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author);
        var missingParent = await Store.CommitAsync(
            StructureRequest(
                "st-3",
                new NovelStructureEdit("ch4", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Chapter, "nope", "000003", "第四章"),
                snapshot2!),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Conflict, missingParent.Status);
        Assert.Equal(NovelErrorCodes.NotFound, missingParent.Conflict!.Code);

        // 制造父子环：A→vol1，B→A，再把 A 挂到 B。
        var snapshotForA = await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author);
        var a = await Store.CommitAsync(
            StructureRequest(
                "st-4",
                new NovelStructureEdit("sa", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Chapter, "vol1", "000004", "A"),
                snapshotForA!),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, a.Status);
        var snapshotForB = await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author);
        var b = await Store.CommitAsync(
            StructureRequest(
                "st-5",
                new NovelStructureEdit("sb", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Chapter, "sa", "000005", "B"),
                snapshotForB!),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, b.Status);

        var snapshotForCycle = await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author);
        var cycle = await Assert.ThrowsAsync<NovelException>(() =>
            Store.CommitAsync(
                StructureRequest(
                    "st-6",
                    new NovelStructureEdit("sa", NovelStructureEditKind.Move, ParentId: "sb"),
                    snapshotForCycle!),
                Scope,
                Author).AsTask());
        Assert.Equal(NovelErrorCodes.InvalidRequest, cycle.Failure.Code);
    }

    [Fact]
    public async Task Subscribe_CancelsAndDrainsBlockedCallbackOnDispose()
    {
        var book = await OpenBookAsync();
        var entered = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        using (Store.Subscribe(
                   book.BookId,
                   "main",
                   Scope,
                   Author,
                   async (_, token) =>
                   {
                       entered.TrySetResult();
                       try
                       {
                           await Task.Delay(Timeout.Infinite, token);
                       }
                       catch (OperationCanceledException)
                       {
                           cancelled.TrySetResult();
                           throw;
                       }
                   }))
        {
            await Store.CommitAsync(WithBook(CreateChapterRequest("ch1", "sub-1"), book.BookId, "main"), Scope, Author);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await Store.DisposeAsync();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
