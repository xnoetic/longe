using System.Text.Json;
using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Context;
using LongePlugins.NovelContext;
using LongePlugins.NovelCore;

namespace Longe.Novel.Context.Tests;

/// <summary>
/// N13 后端故障注入矩阵的「派生发布前」一格（#1055）：发布事务在提交点之前失败。
/// 必证：失败不产生半份发布（无断言、无派生文档、水位不前进 ⇒ 覆盖不会虚假变绿）、
/// 不重调模型；同一发布检查点重放**只发布一次**；最终明确落到 published。
/// <para>对应矩阵文档 <c>public/superpowers/specs/2026-10-31-novel-fault-matrix.md</c>。</para>
/// </summary>
public sealed class NovelProjectionFaultTests : NovelContextTestBase
{
    /// <summary>
    /// 注入点「派生发布前」：publish 的事务在 journal 提交点之前抛错。
    /// </summary>
    [Fact]
    public async Task ProjectionPublishFailsBeforeCommitPoint_PublishesNothing_AndReplayPublishesOnce()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(
            new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var thrown = 0;
        var hooks = new NovelStoreTestHooks
        {
            // 只打断派生发布那一次提交（type = derived），其余写入照常。
            BeforeCommitPoint = (_, type) =>
            {
                if (type == "derived" && Interlocked.Increment(ref thrown) == 1)
                {
                    throw new IOException("injected: publish failed before commit point");
                }
            },
        };
        await using var faulty = new LocalNovelStore(Path.Combine(Root, "novels"), hooks);
        faulty.Startup();

        var extractor = new WorkingExtractor();
        var definition = new NovelProjectionDefinition(
            faulty, faulty, extractor, () => new NovelContextOptions());
        var input = ProjectionInput(book.BookId, snapshot, chapter.Revision, chapter.ContentHash);
        var context = new FakeDurableContext("task-1");

        var extracted = Assert.IsType<DurableTaskStepResult.Advance>(
            await definition.RunAsync(Record(input), context));
        Assert.Equal("publish", extracted.Checkpoint.Phase);
        var publishRecord = Record(input, "publish", extracted.Checkpoint.Body);

        await Assert.ThrowsAsync<IOException>(
            () => definition.RunAsync(publishRecord, context).AsTask());

        // 提交点之前失败 ⇒ 读者看不到任何派生结果，覆盖也不会被记成已完成。
        Assert.Empty((await faulty.QueryClaimsAsync(new StoryClaimQuery(snapshot), Scope, Author)).Claims);
        // 目标小传的文档壳会先被幂等建出来（发布的前提），但 AI 区必须还没有任何内容。
        var derivedAfterFailure = await TargetDocumentAsync(faulty, book.BookId);
        Assert.NotNull(derivedAfterFailure);
        Assert.Empty(derivedAfterFailure!.Blocks);
        Assert.Empty(await faulty.GetWatermarksAsync(book.BookId, "main", Scope, Author));
        Assert.Equal(1, extractor.Calls);

        // 同一 publish 检查点重放：只发布一次，并明确落到 published。
        var first = Assert.IsType<DurableTaskStepResult.Done>(
            await definition.RunAsync(publishRecord, context));
        var firstOutcome = first.Output!.Value.Deserialize<NovelProjectionOutcome>()!;
        Assert.Equal("published", firstOutcome.Outcome);
        var published = await SnapshotOnAsync(faulty, book.BookId);
        var claims = await faulty.QueryClaimsAsync(new StoryClaimQuery(published), Scope, Author);
        Assert.Equal(1, Assert.Single(claims.Claims).Revision);
        var derived = await TargetDocumentAsync(faulty, book.BookId);
        Assert.Contains(derived!.Blocks, block => block.Text == "小传草稿");
        Assert.Equal(1, extractor.Calls);

        // 再重放一次：同一 published 结局，不追加第二份断言/修订。
        var second = Assert.IsType<DurableTaskStepResult.Done>(
            await definition.RunAsync(publishRecord, context));
        Assert.Equal("published", second.Output!.Value.Deserialize<NovelProjectionOutcome>()!.Outcome);
        var replayed = await SnapshotOnAsync(faulty, book.BookId);
        Assert.Equal(published.Revision, replayed.Revision);
        var replayedClaims = await faulty.QueryClaimsAsync(new StoryClaimQuery(replayed), Scope, Author);
        Assert.Equal(1, Assert.Single(replayedClaims.Claims).Revision);
        Assert.Equal(1, extractor.Calls);
    }

    // ---------------------------------------------------------------- 与 NovelProjectionTests 同构的固定输入

    private async ValueTask<NovelDocumentRevision?> TargetDocumentAsync(
        LocalNovelStore store, string bookId)
        => await store.GetDocumentAsync(
            new NovelDocumentQuery(
                bookId, "main", NovelProjectionDefinition.TargetDocumentIdFor("ch1")),
            Scope, Author);

    private async ValueTask<NovelSnapshot> SnapshotOnAsync(LocalNovelStore store, string bookId)
        => (await store.GetSnapshotAsync(bookId, "main", Scope, Author).ConfigureAwait(false))
            ?? throw new InvalidOperationException($"snapshot missing for {bookId}/main");

    private static NovelProjectionInput ProjectionInput(
        string bookId, NovelSnapshot snapshot, long revision, string contentHash)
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
        NovelProjectionInput input, string phase = "extract", JsonElement? body = null)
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
            Authority = new DurableTaskAuthority("/tmp", "profile", "composition"),
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
        };

    /// <summary>确定性提取器：给出固定断言与 AI 区小传文档（与 N04 用例一致）。</summary>
    private sealed class WorkingExtractor : IBiographyExtractor
    {
        /// <summary>已发生的调用次数。</summary>
        public int Calls { get; private set; }

        public string ExtractorVersion => "stub-v1";

        public bool IsAvailable => true;

        public ValueTask<NovelExtractionResult> ExtractAsync(
            NovelExtractionRequest request, CancellationToken cancellation = default)
        {
            Calls++;
            var block = request.Blocks[0];
            var patch = new NovelDerivedPatch(
                request.Snapshot,
                new NovelDerivationCoverage(
                    "stub-v1",
                    "fp-" + request.Snapshot.Revision,
                    new Dictionary<string, long> { [block.DocumentId] = block.Revision },
                    [block.BlockId],
                    DateTimeOffset.UtcNow),
                Documents: request.TargetDocument is { } target
                    ? [target with
                    {
                        Blocks = [new NovelBlock("ai-summary", "小传草稿", NovelBlockOwnership.AiManaged)],
                    }]
                    : null,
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
            return ValueTask.FromResult(new NovelExtractionResult(patch, "fp", "stub-v1"));
        }
    }
}
