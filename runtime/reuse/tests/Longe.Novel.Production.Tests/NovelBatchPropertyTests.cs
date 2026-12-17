using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// N07（#1049）有界可恢复批次的四性质测试：固定种子、固定用例数，失败信息带 seed + case。
/// 覆盖：同一 requestId 重放拿回同一回执、多轮暂停/恢复不产生重复修订、
/// 预算不因恢复被重置、Agent 取消一律 Forbidden。
/// </summary>
public sealed class NovelBatchPropertyTests : IAsyncLifetime
{
    private const int Seed = 20261031;
    private const int Cases = 200;

    private NovelCoreFixture _fixture = null!;
    private StoreContextCompiler _context = null!;

    private NovelCaller Caller => new(_fixture.Scope, _fixture.Author);

    public async Task InitializeAsync()
    {
        _fixture = await NovelCoreFixture.CreateAsync();
        _context = new StoreContextCompiler(_fixture.Store);
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private static void Fail(int index, string detail)
        => throw new Xunit.Sdk.XunitException($"seed={Seed} case={index}: {detail}");

    private NovelProductionService CreateService(RecordingDurableTasks durable, INovelGenerationModel model)
        => new(
            _fixture.Store,
            () => durable,
            () => model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => null,
            () => _context,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));

    private DurableTaskHarness Harness(string taskId, System.Text.Json.JsonElement input, INovelGenerationModel model)
    {
        var harness = new DurableTaskHarness(new NovelBatchEngine(_fixture.Store, () => model, () => NovelModelStatus.AvailableOn("test", "scripted"), () => null, () => _context), taskId: taskId);
        harness.WithInput(input);
        return harness;
    }

    /// <summary>四性质：重放同一回执、暂停/恢复不重复修订、预算不重置、Agent 取消一律 Forbidden。</summary>
    [Fact]
    public async Task Batch_RandomPauseResumeCycles_KeepReceiptsBudgetAndSingleRevision()
    {
        var random = new Random(Seed);
        for (var index = 0; index < Cases; index++)
        {
            // 每个用例一本新书：批次、章节与预算互不串味（共享书时上一批的章纲会把
            // 计划修订推进，用例之间就不再是同一起点）。
            var book = await _fixture.CreateEmptyBookAsync("性质批次书-" + index, $"open-batch-{index}");
            var (planRevision, contractRevision) = await _fixture.SeedApprovedPlanAsync(book.BookId);
            var model = new ScriptedGenerationModel();
            model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
            var durable = new RecordingDurableTasks();
            var service = CreateService(durable, model);
            var maxModelCalls = random.Next(1, 3);
            var proposal = new BatchProposal(
                book.BookId,
                "main",
                planRevision,
                contractRevision,
                [
                    new NovelDocumentRef("volume-outline", planRevision),
                    new NovelDocumentRef("creative-contract", contractRevision),
                ],
                1,
                1,
                new ProductionBudget(maxModelCalls, MaxRepairRounds: 0),
                new ProductionStopConditions(),
                PovEntityId: "shen-yan",
                ContextTokenBudget: 6000);

            var batch = await service.ProposeBatchAsync($"batch-{index}", Caller, proposal);
            // 同一 requestId 重放：同一回执，不新增 durable 任务。
            var replay = await service.ProposeBatchAsync($"batch-{index}", Caller, proposal);
            if (replay.BatchId != batch.BatchId)
            {
                Fail(index, $"同一 requestId 重放拿回不同批次：{batch.BatchId} vs {replay.BatchId}");
            }

            if (replay.State != batch.State
                || replay.Spend.ModelCalls != batch.Spend.ModelCalls
                || replay.TaskIds.Count != batch.TaskIds.Count
                || replay.ChapterStart != batch.ChapterStart
                || replay.ChapterEnd != batch.ChapterEnd)
            {
                Fail(index, $"重放改写了回执：{batch.State}/{batch.Spend.ModelCalls} -> {replay.State}/{replay.Spend.ModelCalls}");
            }

            await service.ApproveBatchAsync($"approve-{index}", Caller, book.BookId, "main", batch.BatchId);
            var approveReplay = await service.ApproveBatchAsync(
                $"approve-{index}", Caller, book.BookId, "main", batch.BatchId);
            if (approveReplay.State != ProductionBatchState.Approved)
            {
                Fail(index, $"批准重放把状态改成了 {approveReplay.State}");
            }

            var taskId = await service.StartBatchAsync($"start-{index}", Caller, book.BookId, "main", batch.BatchId);
            var spendBeforeRun = (await service.GetBatchAsync(Caller, book.BookId, "main", batch.BatchId)).Spend.ModelCalls;

            // 多轮暂停/恢复（尚未落盘）：每轮都必须新增一代任务，预算原样保留。
            var cycles = random.Next(1, 4);
            var latestTaskId = taskId;
            for (var cycle = 0; cycle < cycles; cycle++)
            {
                await service.PauseBatchAsync($"pause-{index}-{cycle}", Caller, book.BookId, "main", batch.BatchId);
                var paused = await service.GetBatchAsync(Caller, book.BookId, "main", batch.BatchId);
                if (paused.State != ProductionBatchState.Paused)
                {
                    Fail(index, $"第 {cycle} 轮暂停后状态是 {paused.State}");
                }

                if (paused.Spend.ModelCalls != spendBeforeRun)
                {
                    Fail(index, $"暂停改了预算：{spendBeforeRun} -> {paused.Spend.ModelCalls}");
                }

                latestTaskId = await service.ResumeBatchAsync(
                    $"resume-{index}-{cycle}", Caller, book.BookId, "main", batch.BatchId);
                var resumed = await service.GetBatchAsync(Caller, book.BookId, "main", batch.BatchId);
                if (!resumed.TaskIds.Contains(latestTaskId))
                {
                    Fail(index, $"恢复的任务 {latestTaskId} 没记进 TaskIds");
                }

                if (string.Equals(latestTaskId, taskId, StringComparison.Ordinal))
                {
                    Fail(index, $"恢复没有开新一代任务，拿回了起始任务 {taskId}");
                }

                // TaskIds 是“当前关联的执行记录”清单（active + 各代 claim 记录体），同一逻辑任务
                // 可能被多条记录引用，判等要按任务 id 而不是按清单去重。
                if (!durable.Creates.Any(create => string.Equals(create.TaskId, latestTaskId, StringComparison.Ordinal)))
                {
                    Fail(index, $"恢复任务 {latestTaskId} 没有真正建到 durable provider 里");
                }

                if (resumed.Spend.ModelCalls != spendBeforeRun)
                {
                    Fail(index, $"恢复改了预算：{spendBeforeRun} -> {resumed.Spend.ModelCalls}");
                }
            }

            // 最新一代任务跑一次：写下的章节最多一个修订。
            var harness = Harness(latestTaskId, durable.Creates[^1].Input, model);
            await harness.RunAsync();
            var afterRun = await service.GetBatchAsync(Caller, book.BookId, "main", batch.BatchId);
            var spendAfterRun = afterRun.Spend.ModelCalls;
            if (spendAfterRun > maxModelCalls)
            {
                Fail(index, $"消耗 {spendAfterRun} 超过预算 {maxModelCalls}");
            }

            var chapterId = NovelIds.ChapterDocumentId(1);
            var historyAfterRun = await _fixture.Store.GetHistoryAsync(
                book.BookId, "main", chapterId, _fixture.Scope, _fixture.Author);
            var revisionsAfterRun = historyAfterRun.Select(item => item.Revision).ToList();
            if (revisionsAfterRun.Distinct().Count() != revisionsAfterRun.Count)
            {
                Fail(index, $"章节出现重复修订号：{string.Join(',', revisionsAfterRun)}");
            }

            // 同一代任务被重新认领：不得再写一遍，也不得再吃预算。
            await harness.RunAsync();
            var historyAgain = await _fixture.Store.GetHistoryAsync(
                book.BookId, "main", chapterId, _fixture.Scope, _fixture.Author);
            if (historyAgain.Count != historyAfterRun.Count)
            {
                Fail(index, $"重跑同一代任务又写了章节：{historyAfterRun.Count} -> {historyAgain.Count}");
            }

            var afterRerun = await service.GetBatchAsync(Caller, book.BookId, "main", batch.BatchId);
            if (afterRerun.Spend.ModelCalls != spendAfterRun)
            {
                Fail(index, $"重跑同一代任务又吃了预算：{spendAfterRun} -> {afterRerun.Spend.ModelCalls}");
            }

            // Agent 取消：任何状态下一律 Forbidden，且不改变批次。
            var beforeCancel = afterRerun;
            var forbidden = await CaptureAsync(async () => await new NovelProductionService(
                    _fixture.Store,
                    () => durable,
                    () => model,
                    () => NovelModelStatus.AvailableOn("test", "scripted"),
                    () => null,
                    () => _context,
                    () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1))
                .CancelBatchAsync(
                    $"cancel-{index}",
                    new NovelCaller(_fixture.Scope, _fixture.Agent),
                    book.BookId,
                    "main",
                    batch.BatchId));
            if (forbidden is not NovelException { Failure.Code: NovelErrorCodes.Forbidden })
            {
                Fail(index, $"Agent 取消没有 Forbidden：{forbidden?.GetType().Name ?? "no failure"}");
            }

            var afterCancel = await service.GetBatchAsync(Caller, book.BookId, "main", batch.BatchId);
            if (afterCancel.State != beforeCancel.State)
            {
                Fail(index, $"被拒绝的取消改了状态：{beforeCancel.State} -> {afterCancel.State}");
            }
        }
    }

    private static async Task<Exception?> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception failure)
        {
            return failure;
        }
    }
}
