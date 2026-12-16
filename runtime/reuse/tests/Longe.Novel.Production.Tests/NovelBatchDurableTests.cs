using System.Runtime.CompilerServices;
using Cordis;
using Microsoft.Extensions.AI;
using Longe.DurableTasks;
using Longe.Llm;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;
using Longe.Storage;
using Longe.Storage.Json;
using LongePlugins.DurableTasks;
using LongePlugins.NovelCore;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// 真实 durable 运行时 + 真实 core 权威的批次闭环：不经过测试用的 harness，
/// 由 durable 调度器认领/推进 <c>novel.production.batch</c>，写稿全部落 core。
/// </summary>
public sealed class NovelBatchDurableTests : IAsyncLifetime
{
    private readonly Cordis.Context _context = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly StorageHub _hub = new();
    private string _home = string.Empty;
    private PluginHandle? _durable;
    private IDurableTasks _tasks = null!;
    private INovelStore _store = null!;
    private INovelProductionService _production = null!;
    private StoreContextCompiler _contextCompiler = null!;

    private NovelScope Scope { get; } = new(NovelScopeDefaults.LocalOwnerId, "longe.novel/durable-tests");

    private NovelActor Author => new(NovelActorKind.Human, Scope.OwnerId);

    private NovelCaller Caller => new(Scope, Author);

    public async Task InitializeAsync()
    {
        _home = Path.Combine(
            Path.GetTempPath(), "longe-novel-durable-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
        _hub.RegisterBackend("main", new JsonStorageBackend(
            new JsonStorageOptions { Directory = Path.Combine(_home, "storage") }));
        _context.Provide<IStorageHub>(_hub);

        _durable = _context.Plugin(
            new DurableTasksPlugin(new DurableTaskPluginOptions
            {
                Backend = "main",
                Home = _home,
                Composition = "novel-durable-tests",
                PollIntervalMs = 40,
                LeaseRetryMs = 40,
                DrainTimeoutMs = 5_000,
            }),
            PluginMountPolicy.Required);
        await _durable.Completion;
        _tasks = _context.Require<IDurableTasks>();

        var core = _context.Plugin(
            new NovelCorePlugin(), new NovelCoreOptions { Root = Path.Combine(_home, "novels") });
        await core.Completion;
        _store = _context.Require<INovelStore>();
        _contextCompiler = new StoreContextCompiler(_store);
        _context.Provide<Longe.Novel.Context.INovelContextService>(_contextCompiler);
        _context.Provide<ILlmClient>(_llm);

        var production = _context.Plugin(
            new NovelProductionPlugin(),
            new NovelProductionOptions { ModelRoute = "test/model" });
        await production.Completion;
        _production = _context.Require<INovelProductionService>();
    }

    public async Task DisposeAsync()
    {
        try
        {
            await _context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch
        {
            // best-effort
        }

        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task RealDurableScheduler_RunsOneChapterBatchToCompletion()
    {
        var book = await _store.CreateBookAsync(
            new NovelCreateBookRequest("open-1", "雪落长街"), Scope, Author);
        var plan = await WritePlanAsync(book.BookId);
        var snapshot = await _store.GetSnapshotAsync(book.BookId, "main", Scope, Author);
        var batch = await _production.ProposeBatchAsync(
            "batch-1", Caller,
            new BatchProposal(
                book.BookId, "main", plan.PlanRevision, plan.ContractRevision,
                [
                    new NovelDocumentRef("volume-outline", plan.PlanRevision),
                    new NovelDocumentRef("creative-contract", plan.ContractRevision),
                ],
                1, 1,
                new ProductionBudget(6, MaxRepairRounds: 0),
                new ProductionStopConditions(),
                PovEntityId: "shen-yan",
                ContextTokenBudget: 6000));
        Assert.NotNull(snapshot);
        await _production.ApproveBatchAsync("approve-1", Caller, book.BookId, "main", batch.BatchId);
        _llm.Reply("{\"plan\":\"第一章：归乡\"}");
        _llm.Reply("{\"title\":\"第一章\",\"bodyMarkdown\":\"雪落长街，第一具尸首不是活人送来的。\","
            + "\"plotChanges\":[],\"characterChanges\":[],\"coverageGaps\":[],\"nextChapterPlan\":null}");

        var taskId = await _production.StartBatchAsync(
            "start-1", Caller, book.BookId, "main", batch.BatchId);
        var record = await _tasks.WaitAsync(taskId, TimeSpan.FromSeconds(60));
        Assert.Equal(DurableTaskStateKind.Terminal, record.State);
        Assert.Equal(DurableTaskOutcome.Completed, record.Outcome);

        var completed = await _production.GetBatchAsync(Caller, book.BookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
        var chapter = await _store.GetDocumentAsync(
            new NovelDocumentQuery(book.BookId, "main", NovelIds.ChapterDocumentId(1)),
            Scope, Author);
        Assert.NotNull(chapter);
        Assert.Contains("雪落长街", string.Join("\n", chapter!.Blocks.Select(block => block.Text)),
            StringComparison.Ordinal);
        Assert.StartsWith("task:", chapter.CommittedBy, StringComparison.Ordinal);
        // 真实调度器下也走编译上下文（章纲 + 正文各一次）。
        Assert.Equal(2, _contextCompiler.CompileCalls);
    }

    /// <summary>
    /// 11.06（#1406）：起草调用已发出、结果未入账时进程死亡。恢复必须停在待核查（不重调模型、
    /// 不写半份正文），已有章节稿保持原修订可读；未知结果只按保守口径入账一次。
    /// </summary>
    [Fact]
    public async Task InterruptedDraftCallWithoutMemo_RecoveryStopsAtPendingVerification_WithoutRecallOrChapterOverwrite()
    {
        var book = await _store.CreateBookAsync(
            new NovelCreateBookRequest("open-1", "雪落长街"), Scope, Author);
        var plan = await WritePlanAsync(book.BookId);
        var original = await WriteChapterAsync(
            book.BookId, "原章正文：作者已定稿，不得被半成品覆盖。");
        var batch = await _production.ProposeBatchAsync(
            "batch-1", Caller,
            new BatchProposal(
                book.BookId, "main", plan.PlanRevision, plan.ContractRevision,
                [
                    new NovelDocumentRef("volume-outline", plan.PlanRevision),
                    new NovelDocumentRef("creative-contract", plan.ContractRevision),
                ],
                1, 1,
                new ProductionBudget(6, MaxRepairRounds: 0),
                new ProductionStopConditions(),
                PovEntityId: "shen-yan",
                ContextTokenBudget: 6000));
        await _production.ApproveBatchAsync("approve-1", Caller, book.BookId, "main", batch.BatchId);
        _llm.Reply("{\"plan\":\"第一章：归乡\"}");
        _llm.Reply("{\"title\":\"未知章\",\"bodyMarkdown\":\"模型越界正文不得落盘。\","
            + "\"plotChanges\":[],\"characterChanges\":[],\"coverageGaps\":[],\"nextChapterPlan\":null}");
        _llm.LoseResultOnCall = 2;

        var taskId = await _production.StartBatchAsync(
            "start-1", Caller, book.BookId, "main", batch.BatchId);
        var faulted = await _tasks.WaitAsync(taskId, TimeSpan.FromSeconds(60));
        Assert.Equal(DurableTaskStateKind.Terminal, faulted.State);
        Assert.Equal(DurableTaskOutcome.Faulted, faulted.Outcome);
        // 章纲与正文各调用一次；正文结果没有 memo，但 in-flight 意图已在权威里。
        Assert.Equal(2, _llm.Calls);
        var inFlight = await _store.GetRecordAsync(
            book.BookId, "main", NovelRecordKinds.Inflight,
            NovelIds.InflightId(batch.BatchId, NovelIds.Memo(batch.BatchId, "ch1:draft")),
            Scope, Author);
        Assert.NotNull(inFlight);
        Assert.Equal(
            ProductionBatchState.Running,
            (await _production.GetBatchAsync(Caller, book.BookId, "main", batch.BatchId)).State);

        // 恢复：暂停世代后再恢复，进入同一 in-flight 意图但没有结果 memo ⇒ 待核查、不重调。
        await _production.PauseBatchAsync("pause-1", Caller, book.BookId, "main", batch.BatchId);
        var resumeTaskId = await _production.ResumeBatchAsync(
            "resume-1", Caller, book.BookId, "main", batch.BatchId);
        var recovered = await _tasks.WaitAsync(resumeTaskId, TimeSpan.FromSeconds(60));
        Assert.Equal(DurableTaskStateKind.Terminal, recovered.State);
        Assert.Equal(DurableTaskOutcome.DeadLetter, recovered.Outcome);

        var blocked = await _production.GetBatchAsync(Caller, book.BookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Blocked, blocked.State);
        Assert.Equal(ProductionHoldReason.OutcomeUnknown, blocked.HoldReason);
        Assert.NotNull(blocked.PendingUnknownCall);
        Assert.EndsWith(":ch1:draft", blocked.PendingUnknownCall!.MemoKey, StringComparison.Ordinal);
        Assert.Equal("第 1 章 · 正文主笔", blocked.PendingUnknownCall.StepDisplayName);
        // 未自动再生成：调用数不变；未知调用按保守口径只入账一次（章纲 1 + 未知 1）。
        Assert.Equal(2, _llm.Calls);
        Assert.Equal(2, blocked.Spend.ModelCalls);

        var chapter = await _store.GetDocumentAsync(
            new NovelDocumentQuery(book.BookId, "main", NovelIds.ChapterDocumentId(1)),
            Scope, Author);
        Assert.NotNull(chapter);
        Assert.Equal(original.Revision, chapter!.Revision);
        var text = string.Join("\n", chapter.Blocks.Select(block => block.Text));
        Assert.Contains("原章正文", text, StringComparison.Ordinal);
        Assert.DoesNotContain("模型越界正文", text, StringComparison.Ordinal);
        Assert.Single(await _store.GetHistoryAsync(
            book.BookId, "main", NovelIds.ChapterDocumentId(1), Scope, Author));
    }

    private async Task<NovelDocumentRevision> WriteChapterAsync(string bookId, string text)
    {
        var snapshot = await _store.GetSnapshotAsync(bookId, "main", Scope, Author);
        var result = await _store.CommitAsync(
            new NovelCommitRequest(
                "seed-chapter",
                new NovelReadSet([]),
                new NovelWriteScope(
                    bookId, "main", [NovelIds.ChapterDocumentId(1)],
                    [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        DocumentId: NovelIds.ChapterDocumentId(1),
                        DocumentKind: NovelDocumentKind.Manuscript,
                        Title: "第一章",
                        ExpectedRevision: 0,
                        InitialBlocks: [new NovelBlock("body", text)]),
                ],
                BaseSnapshot: snapshot),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
        return (await _store.GetDocumentAsync(
            new NovelDocumentQuery(bookId, "main", NovelIds.ChapterDocumentId(1)),
            Scope, Author))!;
    }

    private async Task<(long PlanRevision, long ContractRevision)> WritePlanAsync(string bookId)
    {
        var snapshot = await _store.GetSnapshotAsync(bookId, "main", Scope, Author);
        var outline = await _store.CommitAsync(
            new NovelCommitRequest(
                "seed-plan",
                new NovelReadSet([]),
                new NovelWriteScope(
                    bookId, "main", ["volume-outline"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        DocumentId: "volume-outline",
                        DocumentKind: NovelDocumentKind.Outline,
                        Title: "总纲",
                        ExpectedRevision: 0,
                        InitialBlocks: [new NovelBlock("plan", "第一章：归乡")]),
                ],
                BaseSnapshot: snapshot),
            Scope, Author);
        var contract = await _store.CommitAsync(
            new NovelCommitRequest(
                "seed-contract",
                new NovelReadSet([]),
                new NovelWriteScope(
                    bookId, "main", ["creative-contract"],
                    [NovelWriteOperation.CreateDocument, NovelWriteOperation.UpdateAuthorIntent]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        DocumentId: "creative-contract",
                        DocumentKind: NovelDocumentKind.Custom,
                        Title: "创作契约",
                        ExpectedRevision: 0,
                        InitialBlocks: [new NovelBlock("clauses", "不使用：系统流")]),
                ],
                BaseSnapshot: await _store.GetSnapshotAsync(bookId, "main", Scope, Author),
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Intent: new NovelDocumentRef("creative-contract", 0),
                    ExpectedIntent: null,
                    IntentFollowsWrite: true)),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, outline.Status);
        Assert.Equal(NovelCommitStatus.Committed, contract.Status);
        return (outline.Receipt!.DocumentRevisions["volume-outline"],
            contract.Receipt!.DocumentRevisions["creative-contract"]);
    }
}

/// <summary>按队列返回文本的 <see cref="ILlmClient"/> 替身（真实插件路径，不产生付费调用）。</summary>
public sealed class ScriptedLlmClient : ILlmClient
{
    private readonly Queue<string> _replies = new();

    /// <summary>已发生的调用。</summary>
    public int Calls { get; private set; }

    /// <summary>
    /// 指定的第 N 次调用（1 基）已真实返回结果，但结果在写入 memo 之前丢失（崩溃窗口）。
    /// 用于验证“模型可能已调用但没有结果”的恢复语义，不产生真实模型调用。
    /// </summary>
    public int? LoseResultOnCall { get; set; }

    public ScriptedLlmClient Reply(string text)
    {
        _replies.Enqueue(text);
        return this;
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        if (_replies.Count == 0)
        {
            throw new InvalidOperationException("no scripted llm reply left");
        }

        var reply = _replies.Dequeue();
        if (LoseResultOnCall == Calls)
        {
            LoseResultOnCall = null;
            throw new SimulatedCrashException(
                $"provider call #{Calls} returned but its result was lost before memo");
        }

        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, string.Empty);
    }

    public object? GetService(Type type, object? key = null) => type.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
