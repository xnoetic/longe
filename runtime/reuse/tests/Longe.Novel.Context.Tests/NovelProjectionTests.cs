using System.Text.Json;
using Longe.DurableTasks;
using Longe.Llm;
using Longe.Novel.Core;
using Longe.Novel.Context;
using LongePlugins.NovelContext;

namespace Longe.Novel.Context.Tests;

/// <summary>N04 派生：durable 意图/memo/未知不重调、乱序与作者抢先编辑、只经 core 发布。</summary>
public sealed class NovelProjectionTests : NovelContextTestBase
{
    private static StubExtractor WorkingExtractor(Func<NovelExtractionRequest, NovelExtractionResult>? produce = null)
        => new(produce ?? DefaultProduce(), "stub-v1");

    private static Func<NovelExtractionRequest, NovelExtractionResult> DefaultProduce()
        => request =>
        {
            var block = request.Blocks[0];
            var coverage = new NovelDerivationCoverage(
                "stub-v1",
                "fp-" + request.Snapshot.Revision,
                new Dictionary<string, long> { [block.DocumentId] = block.Revision },
                request.Blocks.Select(b => b.BlockId).ToList(),
                DateTimeOffset.UtcNow);
            var documents = request.TargetDocument is { } target
                ? new List<NovelDerivedDocumentEdit>
                {
                    target with
                    {
                        Blocks = [new NovelBlock("ai-summary", "小传草稿", NovelBlockOwnership.AiManaged)],
                    },
                }
                : null;
            var patch = new NovelDerivedPatch(
                request.Snapshot,
                new NovelDerivationCoverage(
                    coverage.ExtractorVersion,
                    coverage.InputFingerprint,
                    coverage.InputRevisions,
                    request.Blocks.Where(b => !b.Truncated).Select(b => b.BlockId).ToList(),
                    coverage.CompletedAt,
                    request.Blocks.Where(b => b.Truncated).Select(b => b.BlockId).ToList()),
                Documents: documents,
                Claims:
                [
                    new StoryClaim(
                        "cl1",
                        "lin",
                        "经历",
                        "事实",
                        Sources:
                        [
                            new NovelSourceRef(
                                block.DocumentId,
                                block.BlockId,
                                block.Revision,
                                block.Span,
                                ContextHash.Text(block.Text)),
                        ]),
                ]);
            return new NovelExtractionResult(patch, "fp", "stub-v1");
        };

    private static IBiographyExtractor Unavailable()
        => new StubExtractor(
            _ => new NovelExtractionResult(null, "fp", "unconfigured", new NovelFailure(NovelErrorCodes.Unavailable, "未配置")),
            "unconfigured")
        { IsAvailable = false };

    private static NovelProjectionInput ProjectionInput(string bookId, NovelSnapshot snapshot, long revision, string contentHash)
        => new(
            new NovelScope(NovelScopeDefaults.LocalOwnerId, "longe.novel/test"),
            bookId,
            "main",
            "ch1",
            revision,
            contentHash,
            "fp-" + revision,
            "stub-v1",
            NovelProjectionDefinition.TargetDocumentIdFor("ch1"));

    private static DurableTaskRecord Record(
        NovelProjectionInput input,
        string phase = "extract",
        JsonElement? body = null,
        IReadOnlyDictionary<string, JsonElement>? memos = null)
        => new()
        {
            Id = "task-1",
            Kind = NovelProjectionDefinition.KindName,
            RecordVersion = 1,
            DefinitionVersion = 1,
            Revision = 1,
            Etag = "etag-1",
            Owner = NovelScopeDefaults.LocalOwnerId,
            Background = true,
            Input = JsonSerializer.SerializeToElement(input),
            State = DurableTaskStateKind.Running,
            Checkpoint = new DurableTaskCheckpoint(phase, body ?? JsonSerializer.SerializeToElement(input)),
            Memos = memos is null ? null : new Dictionary<string, JsonElement>(memos),
            Authority = new DurableTaskAuthority("/tmp", "profile", "composition"),
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
        };

    [Fact]
    public async Task Request_WithoutConfiguredModel_IsExplicitlyUnavailableAndCreatesNothing()
    {
        var book = await OpenBookAsync();
        var tasks = new FakeDurableTasks();
        var projection = new BiographyProjectionService(Store, Store, Unavailable(), tasks, () => new NovelContextOptions());

        var result = await projection.RequestAsync(
            new NovelProjectionRequest(book.BookId, "main", "req-1"),
            Scope,
            TaskActor);

        Assert.False(result.Accepted);
        Assert.Equal(NovelProjectionState.Unavailable, result.State);
        Assert.Equal(NovelErrorCodes.Unavailable, result.Failure!.Code);
        Assert.Empty(tasks.Creates);

        var status = await projection.GetStatusAsync(book.BookId, "main", Scope, TaskActor);
        Assert.False(status.ExtractorAvailable);
        Assert.Contains(status.Documents, d => d.State == NovelProjectionState.Unavailable);
    }

    [Fact]
    public async Task Request_IsIdempotentOnInputFingerprint_AndSplitsWhenInputChanges()
    {
        var book = await OpenBookAsync();
        var tasks = new FakeDurableTasks();
        var projection = new BiographyProjectionService(Store, Store, WorkingExtractor(), tasks, () => new NovelContextOptions());

        var first = await projection.RequestAsync(
            new NovelProjectionRequest(book.BookId, "main", "req-1", ["ch1"]),
            Scope,
            TaskActor);
        var second = await projection.RequestAsync(
            new NovelProjectionRequest(book.BookId, "main", "req-2", ["ch1"]),
            Scope,
            TaskActor);
        Assert.True(first.Accepted);
        Assert.Equal(first.JobId, second.JobId);
        Assert.Single(tasks.Records);

        // 作者改稿后输入指纹变化：接受为新作业（旧作业仍然保留幂等）。
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var edit = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-1",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "改写后的正文", ExpectedVersion: chapter.BlockVersions["c1"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, edit.Status);

        var third = await projection.RequestAsync(
            new NovelProjectionRequest(book.BookId, "main", "req-3", ["ch1"]),
            Scope,
            TaskActor);
        Assert.True(third.Accepted);
        Assert.NotEqual(first.JobId, third.JobId);
        Assert.Equal(2, tasks.Records.Count);
    }

    [Fact]
    public async Task Definition_ExtractsOnceThenPublishesThroughCore()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var extractor = WorkingExtractor();
        var definition = new NovelProjectionDefinition(Store, Store, extractor, () => new NovelContextOptions());
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);
        var context = new FakeDurableContext("task-1");

        var extracted = await definition.RunAsync(Record(input), context);
        var advance = Assert.IsType<DurableTaskStepResult.Advance>(extracted);
        Assert.Equal("publish", advance.Checkpoint.Phase);
        Assert.Equal(1, extractor.Calls);

        // 第二段：用检查点里的候选发布（重启续跑不会重新调用模型）。
        var publishRecord = Record(input, "publish", advance.Checkpoint.Body);
        var published = await definition.RunAsync(publishRecord, context);
        var done = Assert.IsType<DurableTaskStepResult.Done>(published);
        Assert.Equal(DurableTaskOutcome.Completed, done.Outcome);
        Assert.Equal(1, extractor.Calls);
        var outcome = done.Output!.Value.Deserialize<NovelProjectionOutcome>()!;
        Assert.Equal("published", outcome.Outcome);

        var current = await SnapshotAsync(book.BookId);
        var query = await Store.QueryClaimsAsync(new StoryClaimQuery(current, EntityId: "lin"), Scope, Author);
        Assert.Equal("cl1", Assert.Single(query.Claims).ClaimId);
    }

    [Fact]
    public async Task Definition_RestartAfterArm_DoesNotRecallTheModel()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var extractor = WorkingExtractor();
        var definition = new NovelProjectionDefinition(Store, Store, extractor, () => new NovelContextOptions());
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);

        // 上一代运行已经写过 arm（可能已发起付费调用），但结果没落盘。
        var seeded = new Dictionary<string, JsonElement>
        {
            ["arm"] = JsonSerializer.SerializeToElement(new ProjectionArmMarker("previous-run")),
        };
        var result = await definition.RunAsync(
            Record(input, memos: seeded),
            new FakeDurableContext("task-1", seeded));

        var done = Assert.IsType<DurableTaskStepResult.Done>(result);
        Assert.Equal(DurableTaskOutcome.Faulted, done.Outcome);
        Assert.Equal("outcome-unknown", done.Output!.Value.Deserialize<NovelProjectionOutcome>()!.Outcome);
        Assert.Equal(0, extractor.Calls);
    }

    [Fact]
    public async Task Definition_SupersededWhenAuthorEditedFirst()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);

        var edit = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-1",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "作者抢先改写", ExpectedVersion: chapter.BlockVersions["c1"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, edit.Status);

        var extractor = WorkingExtractor();
        var definition = new NovelProjectionDefinition(Store, Store, extractor, () => new NovelContextOptions());
        var result = await definition.RunAsync(Record(input), new FakeDurableContext("task-1"));

        var done = Assert.IsType<DurableTaskStepResult.Done>(result);
        Assert.Equal(DurableTaskOutcome.Completed, done.Outcome);
        Assert.Equal("superseded", done.Output!.Value.Deserialize<NovelProjectionOutcome>()!.Outcome);
        Assert.Equal(0, extractor.Calls);
    }

    [Fact]
    public async Task CommitNotification_IsDebouncedAndUnblocked()
    {
        var book = await OpenBookAsync();
        var tasks = new FakeDurableTasks();
        var projection = new BiographyProjectionService(
            Store,
            Store,
            WorkingExtractor(),
            tasks,
            () => new NovelContextOptions { DebounceMilliseconds = 80 });
        using var subscription = Store.SubscribeAll((maintenance, token) =>
        {
            _ = token;
            projection.OnDocumentCommitted(maintenance);
            return ValueTask.CompletedTask;
        });

        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        for (var i = 1; i <= 2; i++)
        {
            var edit = await Store.CommitAsync(
                new NovelCommitRequest(
                    $"edit-{i}",
                    new NovelReadSet([], Complete: true),
                    new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                    [
                        new NovelChange(
                            NovelChangeKind.PatchBlocks,
                            "ch1",
                            BlockPatches:
                            [
                                new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, $"第 {i} 次改写", ExpectedVersion: chapter.BlockVersions["c1"]),
                            ]),
                    ]),
                Scope,
                Author);
            Assert.Equal(NovelCommitStatus.Committed, edit.Status);
            chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        }

        // 保存本身不等模型；等合并窗口结束后只有一次派生，且用的是最终修订。
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (tasks.Creates.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Single(tasks.Creates);
        var input = tasks.Creates[0].Input.Deserialize<NovelProjectionInput>()!;
        Assert.Equal(chapter.Revision, input.Revision);

        await projection.DisposeAsync();
        Assert.True(projection.IsClosing);
    }

    [Fact]
    public async Task Status_ReportsPublishedDocumentAsIdle()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var extractor = WorkingExtractor();
        var definition = new NovelProjectionDefinition(Store, Store, extractor, () => new NovelContextOptions());
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);
        var context = new FakeDurableContext("task-1");
        var advance = Assert.IsType<DurableTaskStepResult.Advance>(await definition.RunAsync(Record(input), context));
        await definition.RunAsync(Record(input, "publish", advance.Checkpoint.Body), context);

        var tasks = new FakeDurableTasks();
        var projection = new BiographyProjectionService(Store, Store, extractor, tasks, () => new NovelContextOptions());
        var status = await projection.GetStatusAsync(book.BookId, "main", Scope, TaskActor);
        Assert.True(status.ExtractorAvailable);
        var document = status.Documents.Single(d => d.DocumentId == "ch1");
        Assert.Equal(NovelProjectionState.Idle, document.State);
        Assert.Equal(chapter.Revision, document.CompletedRevision);
        // 未派生过的章节保持 Idle（不是“已同步”）。
        Assert.Equal(NovelProjectionState.Idle, status.Documents.Single(d => d.DocumentId == "ch2").State);
    }

    [Fact]
    public async Task Definition_WritesDerivedCharacterDocumentAndLeavesManuscriptUntouched()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var extractor = WorkingExtractor();
        var definition = new NovelProjectionDefinition(Store, Store, extractor, () => new NovelContextOptions());
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);
        var context = new FakeDurableContext("task-1");
        var advance = Assert.IsType<DurableTaskStepResult.Advance>(await definition.RunAsync(Record(input), context));
        var published = Assert.IsType<DurableTaskStepResult.Done>(
            await definition.RunAsync(Record(input, "publish", advance.Checkpoint.Body), context));
        Assert.Equal("published", published.Output!.Value.Deserialize<NovelProjectionOutcome>()!.Outcome);

        var after = await SnapshotAsync(book.BookId);
        Assert.True(after.DocumentRevisions.ContainsKey("bio-ch1"));
        var bio = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "bio-ch1"), Scope, Author))!;
        Assert.Equal(NovelDocumentKind.Character, bio.Kind);
        Assert.Contains(bio.Blocks, b => b.BlockId == "ai-summary" && b.Ownership == NovelBlockOwnership.AiManaged);

        // 正文没被派生污染（修订与块都没变）。
        var manuscript = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        Assert.Equal(chapter.Revision, manuscript.Revision);
        Assert.Equal(chapter.Blocks, manuscript.Blocks);
    }

    [Fact]
    public async Task Notification_IgnoresDerivedDocumentEvents()
    {
        var book = await OpenBookAsync();
        var tasks = new FakeDurableTasks();
        var projection = new BiographyProjectionService(
            Store,
            Store,
            WorkingExtractor(),
            tasks,
            () => new NovelContextOptions { DebounceMilliseconds = 0 });
        var scope = new NovelScope(NovelScopeDefaults.LocalOwnerId, "longe.novel/test");

        // 派生自己产生的 DocumentCommitted 不能再触发提取（否则自激无限循环）。
        projection.OnDocumentCommitted(new NovelMaintenanceEvent(
            scope,
            new NovelStoreEvent(
                scope,
                book.BookId,
                "main",
                new NovelOutboxEvent(
                    1,
                    book.BookId,
                    "main",
                    NovelOutboxEventKind.DocumentCommitted,
                    "tx-1",
                    DateTimeOffset.UtcNow,
                    Document: new NovelDocumentCommittedEvent(
                        "ch1", 1, 2, "hash", ["ai-summary"], "task:novel-projection", DerivationVersion: "llm/x/schema-1")))));

        // 派生文档（bio-*）的提交同样不算正文变更。
        projection.OnDocumentCommitted(new NovelMaintenanceEvent(
            scope,
            new NovelStoreEvent(
                scope,
                book.BookId,
                "main",
                new NovelOutboxEvent(
                    2,
                    book.BookId,
                    "main",
                    NovelOutboxEventKind.DocumentCommitted,
                    "tx-1",
                    DateTimeOffset.UtcNow,
                    Document: new NovelDocumentCommittedEvent(
                        "bio-ch1", null, 1, "hash", ["ai-summary"], "task:novel-projection")))));

        await Task.Delay(150);
        Assert.Empty(tasks.Creates);
        await projection.DisposeAsync();
    }

    [Fact]
    public async Task Definition_TruncatesLongBlockWithExactSpanAndLeavesPending()
    {
        var longText = new string('文', 700);
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "long-book",
                "长块",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [new NovelBlock("c1", longText, NovelBlockOwnership.Author)]),
                ]),
            Scope,
            Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var extractor = WorkingExtractor();
        var definition = new NovelProjectionDefinition(
            Store,
            Store,
            extractor,
            () => new NovelContextOptions { MaxBlockCharacters = 300 });
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);
        var context = new FakeDurableContext("task-1");
        var advance = Assert.IsType<DurableTaskStepResult.Advance>(await definition.RunAsync(Record(input), context));
        var patch = advance.Checkpoint.Body!.Value.Deserialize<NovelDerivedPatch>()!;
        Assert.Contains("c1", patch.Coverage.PendingBlockIds!);

        var published = Assert.IsType<DurableTaskStepResult.Done>(
            await definition.RunAsync(Record(input, "publish", advance.Checkpoint.Body), context));
        Assert.Equal("published", published.Output!.Value.Deserialize<NovelProjectionOutcome>()!.Outcome);

        // 来源用精确区间 + 前缀哈希：core 的整块校验不会失败。
        var current = await SnapshotAsync(book.BookId);
        var claim = Assert.Single((await Store.QueryClaimsAsync(new StoryClaimQuery(current, EntityId: "lin"), Scope, Author)).Claims);
        var source = Assert.Single(claim.Sources!);
        Assert.Equal(new NovelSourceSpan(0, 300), source.Span);
        Assert.Equal(ContextHash.Text(longText[..300]), source.QuoteHash);

        // 覆盖仍然不完整（该块后半段没处理）。
        var watermark = Assert.Single(
            await Store.GetWatermarksAsync(book.BookId, "main", Scope, Author),
            w => w.DocumentId == "ch1");
        Assert.Contains("c1", watermark.PendingBlockIds!);
    }

    [Fact]
    public async Task Definition_ResumesFromResultMemoAfterCheckpointCrash()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var extractor = WorkingExtractor();
        var definition = new NovelProjectionDefinition(Store, Store, extractor, () => new NovelContextOptions());
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);

        var first = new FakeDurableContext("task-1");
        Assert.IsType<DurableTaskStepResult.Advance>(await definition.RunAsync(Record(input), first));
        Assert.Equal(1, extractor.Calls);

        // 模拟“结果已落 memo、检查点没推进”的崩溃：新世代用同一批 memo 重跑 extract。
        var restarted = new FakeDurableContext("task-1", first.Memos);
        var resumed = Assert.IsType<DurableTaskStepResult.Advance>(
            await definition.RunAsync(Record(input, memos: first.Memos), restarted));
        Assert.Equal("publish", resumed.Checkpoint.Phase);
        Assert.Equal(1, extractor.Calls); // 没有重调模型
        Assert.Equal(1, extractor.Calls); // 没有重调模型
    }

    [Fact]
    public async Task Definition_PublishReplayIsIdempotent()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var definition = new NovelProjectionDefinition(Store, Store, WorkingExtractor(), () => new NovelContextOptions());
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);
        var context = new FakeDurableContext("task-1");
        var advance = Assert.IsType<DurableTaskStepResult.Advance>(await definition.RunAsync(Record(input), context));
        var publishRecord = Record(input, "publish", advance.Checkpoint.Body);

        var first = Assert.IsType<DurableTaskStepResult.Done>(await definition.RunAsync(publishRecord, context));
        var afterFirst = await SnapshotAsync(book.BookId);
        var second = Assert.IsType<DurableTaskStepResult.Done>(await definition.RunAsync(publishRecord, context));
        var afterSecond = await SnapshotAsync(book.BookId);

        Assert.Equal("published", first.Output!.Value.Deserialize<NovelProjectionOutcome>()!.Outcome);
        Assert.Equal("published", second.Output!.Value.Deserialize<NovelProjectionOutcome>()!.Outcome);
        Assert.Equal(afterFirst.Revision, afterSecond.Revision);
        var claim = Assert.Single((await Store.QueryClaimsAsync(new StoryClaimQuery(afterSecond, EntityId: "lin"), Scope, Author)).Claims);
        Assert.Equal(1, claim.Revision);
    }

    [Fact]
    public async Task Definition_CorruptPublishInputFailsClosed()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var definition = new NovelProjectionDefinition(Store, Store, WorkingExtractor(), () => new NovelContextOptions());
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);

        // 检查点里的候选包坏了：必须失败关闭，而不是用缺省 scope 兜底写别人的书。
        var corrupt = Record(input, "publish", JsonSerializer.SerializeToElement("not-a-patch"));
        var result = await definition.RunAsync(corrupt, new FakeDurableContext("task-1"));
        var done = Assert.IsType<DurableTaskStepResult.Done>(result);
        Assert.Equal(DurableTaskOutcome.Faulted, done.Outcome);
        Assert.Equal("invalid-input", done.Output!.Value.Deserialize<NovelProjectionOutcome>()!.Outcome);

        var after = await SnapshotAsync(book.BookId);
        Assert.False(after.DocumentRevisions.ContainsKey("bio-ch1"));
        Assert.Empty((await Store.QueryClaimsAsync(new StoryClaimQuery(after), Scope, Author)).Claims);
    }

    [Fact]
    public async Task Definition_RecoveredPatchKeepsOversizePending()
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "two-block-book",
                "两块",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [new NovelBlock("c1", "第一段"), new NovelBlock("c2", "第二段")]),
                ]),
            Scope,
            Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var extractor = WorkingExtractor();
        // 只送一块进模型：另一块必须作为 pending 记在最终 patch 里。
        var definition = new NovelProjectionDefinition(
            Store, Store, extractor, () => new NovelContextOptions { MaxInputBlocks = 1 });
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);

        var first = new FakeDurableContext("task-1");
        var live = Assert.IsType<DurableTaskStepResult.Advance>(await definition.RunAsync(Record(input), first));
        var livePatch = live.Checkpoint.Body!.Value.Deserialize<NovelDerivedPatch>()!;
        Assert.Contains("c2", livePatch.Coverage.PendingBlockIds!);

        // 从 result memo 恢复：拿到的必须是**同一份最终 patch**（超限 pending 不能丢）。
        var restarted = new FakeDurableContext("task-1", first.Memos);
        var recovered = Assert.IsType<DurableTaskStepResult.Advance>(
            await definition.RunAsync(Record(input, memos: first.Memos), restarted));
        var recoveredPatch = recovered.Checkpoint.Body!.Value.Deserialize<NovelDerivedPatch>()!;
        Assert.Equal(livePatch.Coverage.PendingBlockIds!, recoveredPatch.Coverage.PendingBlockIds!);
        Assert.Equal(livePatch.Coverage.IndexedBlockIds, recoveredPatch.Coverage.IndexedBlockIds);
        Assert.Equal(1, extractor.Calls);
    }

    [Fact]
    public async Task Definition_TransportFailureIsOutcomeUnknownAndNeverRecalls()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        // 传输中断：可能已经计费。
        var extractor = new StubExtractor(
            _ => new NovelExtractionResult(
                null,
                "fp",
                "stub-v1",
                new NovelFailure(NovelErrorCodes.OutcomeUnknown, "transport reset after submit")),
            "stub-v1");
        var definition = new NovelProjectionDefinition(Store, Store, extractor, () => new NovelContextOptions());
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);

        var first = new FakeDurableContext("task-1");
        var done = Assert.IsType<DurableTaskStepResult.Done>(await definition.RunAsync(Record(input), first));
        Assert.Equal(DurableTaskOutcome.Faulted, done.Outcome);
        var outcome = done.Output!.Value.Deserialize<NovelProjectionOutcome>()!;
        Assert.Equal("outcome-unknown", outcome.Outcome);
        Assert.Equal(NovelErrorCodes.OutcomeUnknown, outcome.Code);
        Assert.Equal(1, extractor.Calls);

        // 重启：result memo 里保存的是 unknown 结局 ⇒ 保持 unknown，且绝不重调。
        var restarted = new FakeDurableContext("task-1", first.Memos);
        var resumed = Assert.IsType<DurableTaskStepResult.Done>(
            await definition.RunAsync(Record(input, memos: first.Memos), restarted));
        Assert.Equal(DurableTaskOutcome.Faulted, resumed.Outcome);
        Assert.Equal("outcome-unknown", resumed.Output!.Value.Deserialize<NovelProjectionOutcome>()!.Outcome);
        Assert.Equal(1, extractor.Calls);

        // 状态图：显示结果未知（可能已计费），不是“未配置”也不是确定失败。
        var tasks = new FakeDurableTasks();
        var projection = new BiographyProjectionService(Store, Store, extractor, tasks, () => new NovelContextOptions());
        var trigger = await projection.RequestAsync(
            new NovelProjectionRequest(book.BookId, "main", "req-unknown", ["ch1"]), Scope, TaskActor);
        Assert.True(trigger.Accepted);
        tasks.Settle(
            trigger.JobId!,
            DurableTaskOutcome.Faulted,
            JsonSerializer.SerializeToElement(new NovelProjectionOutcome(
                "outcome-unknown",
                NovelErrorCodes.OutcomeUnknown,
                Message: "transport reset after submit")));
        var status = await projection.GetStatusAsync(book.BookId, "main", Scope, TaskActor);
        Assert.True(status.ExtractorAvailable); // 模型是可用的：失败来自调用本身
        var document = status.Documents.Single(d => d.DocumentId == "ch1");
        Assert.Equal(NovelProjectionState.OutcomeUnknown, document.State);
        Assert.Contains("结果未知", document.LastError);
        Assert.Empty((await Store.QueryClaimsAsync(new StoryClaimQuery(snapshot), Scope, Author)).Claims);
    }

    [Fact]
    public async Task Definition_RequestExtensionAcceptanceFailureIsUnknownAndNeverRecalled()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        // RequestExtension 涵盖 2xx acceptance 失败：请求可能已送达并计费。
        var scheduler = new StubChatClient(null, new LlmException("2xx acceptance failed", LlmErrorCodes.RequestExtension));
        var extractor = new LlmBiographyExtractor(
            () => scheduler,
            () => new NovelContextOptions { ExtractorProvider = "test", ExtractorModel = "review" });
        var definition = new NovelProjectionDefinition(Store, Store, extractor, () => new NovelContextOptions());
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);

        var first = new FakeDurableContext("task-1");
        var done = Assert.IsType<DurableTaskStepResult.Done>(await definition.RunAsync(Record(input), first));
        Assert.Equal(DurableTaskOutcome.Faulted, done.Outcome);
        var outcome = done.Output!.Value.Deserialize<NovelProjectionOutcome>()!;
        Assert.Equal("outcome-unknown", outcome.Outcome);
        Assert.Equal(NovelErrorCodes.OutcomeUnknown, outcome.Code);

        // 重启：从 result memo 恢复同一结局，绝不重调模型。
        var restarted = new FakeDurableContext("task-1", first.Memos);
        var resumed = Assert.IsType<DurableTaskStepResult.Done>(
            await definition.RunAsync(Record(input, memos: first.Memos), restarted));
        Assert.Equal("outcome-unknown", resumed.Output!.Value.Deserialize<NovelProjectionOutcome>()!.Outcome);
        // 只打过一次 provider（恢复读 memo，没有再调用）。
        Assert.Single(scheduler.Calls);
        Assert.Empty((await Store.QueryClaimsAsync(new StoryClaimQuery(snapshot), Scope, Author)).Claims);
    }
}
