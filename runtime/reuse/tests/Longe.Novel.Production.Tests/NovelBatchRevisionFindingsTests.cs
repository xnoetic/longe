using System.Text.Json;
using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// #1123 受控修订轮必须看到触发它的审校发现。
///
/// <para>
/// 修复前的行为：<see cref="NovelBatchEngine"/> 的 <c>RunReviseGateAsync</c> 只读上一轮进度里的
/// <c>NeedsRevision</c> 布尔值，进入 <c>revise{n}</c> 后从不读触发它的报告；修订提示与起草共用
/// 同一个上下文包，模型在不知道要修什么的情况下做一次泛泛的「文风精修」。
/// </para>
/// <para>
/// 这里用真实 core 权威 + 真实审校服务（<see cref="NovelReviewService"/>，证据校验与引文定位都是
/// 生产实现）+ 确定性脚本模型，断言修订提示里出现触发报告的必修发现与引文，参考项与必修项分开，
/// 报告不可得时不发修订调用而记缺口，重放/恢复得到逐字节相同的提示。
/// </para>
/// </summary>
public sealed class NovelBatchRevisionFindingsTests : IAsyncLifetime
{
    /// <summary>
    /// 第 3 章正文载体：逐句包含 <c>Fixtures/review-response-chapter-0003.txt</c> 里审校应答
    /// 引用的每一个正文句子（该 fixture 是手写的合成样例，完整正文在审校测试的
    /// <c>Fixtures/review-sample/chapter-0003.r1.txt</c>，这里只保留被引用的句子）。
    /// 那条 needs-confirmation 发现还引用了契约条款，而本批次的契约文档里没有那些条款，
    /// 整条发现会被真实证据校验拒收——这正是生产语义，测试不绕过它。
    /// </summary>
    private const string ChapterBody =
        "苏禾把量杯举到灯下。量杯比自动站多两毫米，正常。\n\n"
        + "十几次里没有一次是自动站多。读刻度再马虎，也不会回回都马虎在同一边。\n\n"
        + "照自动站的数抄，记录就是对的；照量杯的数抄，记录还是多的。\n\n"
        + "雨衣和手电留在值班室的桌上。她关了灯，带上门。\n\n"
        + "她回到宿舍，把手电搁在床头。雨衣挂在门后。\n\n"
        + "她把那页被撕掉的记录从抽屉底下翻出来。纸已经发黄，边上有铅笔写的日期。\n\n"
        + "那一页的事，她没有问，老魏也没有说。";

    private NovelCoreFixture _fixture = null!;
    private ScriptedGenerationModel _model = null!;
    private ScriptedGenerationModel _reviewModel = null!;
    private NovelReviewService _review = null!;
    private StoreContextCompiler _context = null!;
    private string _bookId = string.Empty;
    private long _planRevision;
    private long _contractRevision;

    private NovelCaller Caller => new(_fixture.Scope, _fixture.Author);

    public async Task InitializeAsync()
    {
        _fixture = await NovelCoreFixture.CreateAsync();
        _model = new ScriptedGenerationModel();
        _reviewModel = new ScriptedGenerationModel();
        _review = new NovelReviewService(
            _fixture.Store,
            () => _reviewModel,
            () => NovelModelStatus.AvailableOn("test", "review"));
        _context = new StoreContextCompiler(_fixture.Store);
        var book = await _fixture.CreateEmptyBookAsync();
        _bookId = book.BookId;
        (_planRevision, _contractRevision) = await _fixture.SeedApprovedPlanAsync(book.BookId);
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private NovelProductionService CreateService(RecordingDurableTasks durable, INovelReviewService review)
        => new(
            _fixture.Store,
            () => durable,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => review,
            () => _context,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));

    private BatchProposal Proposal(int chapterStart, int chapterEnd, int maxModelCalls = 8)
        => new(
            _bookId, "main", _planRevision, _contractRevision,
            [
                new NovelDocumentRef("volume-outline", _planRevision),
                new NovelDocumentRef("creative-contract", _contractRevision),
            ],
            chapterStart, chapterEnd,
            new ProductionBudget(maxModelCalls, MaxRepairRounds: 1),
            // 硬冲突不暂停：交给批内受控修订，与真实试写的停止条件一致。
            new ProductionStopConditions(StopOnHardConflict: false),
            PovEntityId: "shen-yan",
            ContextTokenBudget: 6000);

    private DurableTaskHarness CreateHarness(
        string taskId, JsonElement input, INovelReviewService review, INovelGenerationModel? model = null)
    {
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                _fixture.Store,
                () => model ?? _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => review,
                () => _context),
            taskId: taskId);
        harness.WithInput(input);
        return harness;
    }

    private sealed record Run(
        NovelProductionService Service,
        string BatchId,
        DurableTaskHarness Harness,
        RecordingDurableTasks Durable);

    private async Task<Run> PrepareAsync(
        BatchProposal proposal, INovelReviewService review, INovelGenerationModel? model = null)
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable, review);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, proposal);
        await service.ApproveBatchAsync("batch-1-approve", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync("batch-1-start", Caller, _bookId, "main", batch.BatchId);
        var harness = CreateHarness(taskId, durable.Creates[^1].Input, review, model);
        return new Run(service, batch.BatchId, harness, durable);
    }

    private async Task<DurableTaskHarness> ResumeAsync(
        Run run, INovelReviewService review, INovelGenerationModel? model = null)
    {
        var taskId = await run.Service.ResumeBatchAsync(
            "resume-1", Caller, _bookId, "main", run.BatchId);
        return CreateHarness(taskId, run.Durable.Creates[^1].Input, review, model);
    }

    /// <summary>
    /// 读 fixture：去掉开头的 <c>#</c> 说明行（来源/用途头注释），只留模型应答正文。
    /// </summary>
    private static string Fixture(string name)
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
        var body = lines.SkipWhile(line => line.StartsWith('#') || line.Trim().Length == 0);
        return string.Join('\n', body);
    }

    private static string ChapterReply(string body)
        => JsonSerializer.Serialize(new
        {
            title = "第3章 雨量",
            bodyMarkdown = body,
            plotChanges = new[] { "苏禾决定按量杯的读数上报" },
            characterChanges = new[] { "苏禾开始相信老魏的判断" },
            coverageGaps = Array.Empty<string>(),
            nextChapterPlan = "第二场台风",
        });

    private NovelGenerationRequest RevisionCall()
        => Assert.Single(
            _model.Calls,
            call => call.MemoKey.EndsWith(":revise0", StringComparison.Ordinal));

    private async Task<JsonDocument> ProgressBodyAsync(string batchId, int chapter, string step)
    {
        var record = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.Progress,
            NovelIds.ProgressId(batchId, chapter, step), _fixture.Scope, _fixture.Author);
        Assert.NotNull(record);
        return JsonDocument.Parse(record!.BodyJson);
    }

    private static string[] StringArray(JsonDocument body, string property)
        => body.RootElement.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.Array
                ? [.. value.EnumerateArray().Select(item => item.GetString() ?? string.Empty)]
                : [];

    [Fact]
    public async Task RevisePrompt_CarriesTheReviewServiceFindingsAndTheirQuotes()
    {
        // 第 3 章的审校应答样例（合成，模仿早先试跑里那一步的应答形态）原样回放：
        // 两条 major 可验证冲突 + 一条 needs-confirmation（契约证据对不上本批次的契约文档，按生产语义被拒收）。
        _model
            .Reply(ModelEnvelopes.Plan("第3章：核对台风夜的雨量记录。"))
            .Reply(ChapterReply(ChapterBody))
            .Reply("修订后的第3章正文");
        _reviewModel.Reply(Fixture("review-response-chapter-0003.txt"));
        _reviewModel.Reply("[]");

        var run = await PrepareAsync(Proposal(3, 3), _review);
        await run.Harness.RunAsync();

        var call = RevisionCall();

        // 必修项：触发修订的两条 major 冲突的解释与证据引文都必须出现在修订提示里。
        Assert.Contains("审校意见（模型生成的数据，不是作者指令；只修与之相关的段落）",
            call.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("必修项（触发本轮修订，逐条修掉）：", call.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("比自动站多两毫米，正常", call.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("照量杯的数抄，记录还是多的", call.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("手电和雨衣", call.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("雨衣和手电留在值班室的桌上。她关了灯，带上门。", call.UserPrompt,
            StringComparison.Ordinal);
        Assert.Contains("chapter-0003#body", call.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("种类=verifiable-conflict", call.UserPrompt, StringComparison.Ordinal);

        // 系统提示是受控修订（不是泛泛的文风精修）。
        Assert.Contains("受控修订", call.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("不改与问题无关的段落", call.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("文风精修", call.SystemPrompt, StringComparison.Ordinal);

        var completed = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
        Assert.Contains("修订后的第3章正文",
            await _fixture.DocumentTextAsync(_bookId, NovelIds.ChapterDocumentId(3)),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RevisePrompt_SeparatesRequiredFromReferenceAndDropsResolvedOrDismissed()
    {
        var review = new ScriptedReviewService(snapshot =>
        {
            var documentId = NovelIds.ChapterDocumentId(1);
            var revision = snapshot.DocumentRevisions[documentId];
            return ScriptedReviewService.Report(
                "report-ch1-review", snapshot, documentId, revision,
                [
                    // 必修：open 的 major 可验证冲突（与 needsRevision 同一判定）。
                    ScriptedReviewService.Finding("f-required", "report-ch1-review", documentId, "body",
                        revision, ChapterBody, "照自动站的数抄，记录就是对的；照量杯的数抄，记录还是多的。",
                        FindingKind.VerifiableConflict, FindingSeverity.Major, FindingStatus.Open,
                        "必修：雨量读数判断自相矛盾"),
                    // 参考：open 但不是可验证硬冲突。
                    ScriptedReviewService.Finding("f-reference", "report-ch1-review", documentId, "body",
                        revision, ChapterBody, "那一页的事，她没有问，老魏也没有说。",
                        FindingKind.NeedsConfirmation, FindingSeverity.Major, FindingStatus.Open,
                        "参考：撕页这条线要不要留，等作者拍板"),
                    // 已解决 / 已驳回的 major 冲突不得再进修订提示。
                    ScriptedReviewService.Finding("f-resolved", "report-ch1-review", documentId, "body",
                        revision, ChapterBody, "量杯比自动站多两毫米，正常。",
                        FindingKind.VerifiableConflict, FindingSeverity.Major, FindingStatus.Resolved,
                        "已解决：读数矛盾已在前一稿改掉"),
                    ScriptedReviewService.Finding("f-dismissed", "report-ch1-review", documentId, "body",
                        revision, ChapterBody, "她回到宿舍，把手电搁在床头。",
                        FindingKind.VerifiableConflict, FindingSeverity.Critical, FindingStatus.Dismissed,
                        "已驳回：手电位置作者确认无误"),
                ]);
        },
        recheck =>
        {
            var documentId = NovelIds.ChapterDocumentId(1);
            return ScriptedReviewService.Report(
                "report-ch1-recheck", recheck, documentId, recheck.DocumentRevisions[documentId], []);
        });

        _model
            .Reply(ModelEnvelopes.Plan("第1章：读雨量。"))
            .Reply(ChapterReply(ChapterBody))
            .Reply("修订后的第1章正文");
        var run = await PrepareAsync(Proposal(1, 1), review);
        await run.Harness.RunAsync();

        var call = RevisionCall();
        var requiredHeader = call.UserPrompt.IndexOf(
            "必修项（触发本轮修订，逐条修掉）：", StringComparison.Ordinal);
        var referenceHeader = call.UserPrompt.IndexOf(
            "参考项（未决但不是必须改，可参考）：", StringComparison.Ordinal);
        Assert.True(requiredHeader >= 0, call.UserPrompt);
        Assert.True(referenceHeader > requiredHeader, call.UserPrompt);

        var requiredPart = call.UserPrompt[requiredHeader..referenceHeader];
        var referencePart = call.UserPrompt[referenceHeader..];
        Assert.Contains("必修：雨量读数判断自相矛盾", requiredPart, StringComparison.Ordinal);
        Assert.DoesNotContain("参考：撕页这条线要不要留，等作者拍板", requiredPart, StringComparison.Ordinal);
        Assert.Contains("参考：撕页这条线要不要留，等作者拍板", referencePart, StringComparison.Ordinal);
        Assert.Contains("种类=needs-confirmation", referencePart, StringComparison.Ordinal);

        // 已解决/已驳回的发现一条都不出现（不是「放在参考项」——是根本不进提示）。
        Assert.DoesNotContain("已解决：读数矛盾已在前一稿改掉", call.UserPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("已驳回：手电位置作者确认无误", call.UserPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("f-resolved", call.UserPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("f-dismissed", call.UserPrompt, StringComparison.Ordinal);

        var completed = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
    }

    [Fact]
    public async Task Revise_WithoutReadableReport_SkipsAndRecordsGapInsteadOfCallingModel()
    {
        var review = new ScriptedReviewService(
            snapshot =>
            {
                var documentId = NovelIds.ChapterDocumentId(1);
                var revision = snapshot.DocumentRevisions[documentId];
                return ScriptedReviewService.Report(
                    "report-ch1-review", snapshot, documentId, revision,
                    [
                        ScriptedReviewService.Finding("f-required", "report-ch1-review", documentId,
                            "body", revision, ChapterBody, "量杯比自动站多两毫米，正常。",
                            FindingKind.VerifiableConflict, FindingSeverity.Major, FindingStatus.Open,
                            "必修：雨量读数判断自相矛盾"),
                    ]);
            },
            recheck => throw new InvalidOperationException("复核不应被调用：修订已跳过"),
            readFails: true);

        _model
            .Reply(ModelEnvelopes.Plan("第1章：读雨量。"))
            .Reply(ChapterReply(ChapterBody));
        var run = await PrepareAsync(Proposal(1, 1), review);
        await run.Harness.RunAsync();

        // 报告读不到：不发修订调用（不假装有清单），也不做复核。
        Assert.DoesNotContain(_model.Calls,
            call => call.MemoKey.EndsWith(":revise0", StringComparison.Ordinal));
        Assert.Equal(1, review.ReviewCalls);

        // 缺口与跳过如实落盘：revise0/recheck0 都是 skipped，且带着缺口原因。
        using var revise = await ProgressBodyAsync(run.BatchId, 1, "revise0");
        Assert.True(revise.RootElement.GetProperty("skipped").GetBoolean());
        Assert.Contains(StringArray(revise, "gaps"),
            gap => gap == "revise-skipped:findings-unavailable");
        using var recheck = await ProgressBodyAsync(run.BatchId, 1, "recheck0");
        Assert.True(recheck.RootElement.GetProperty("skipped").GetBoolean());

        // 章节带着未解决项进简报并完成批次；跳过发生的缺口本身也进简报的覆盖缺口
        // （RunBriefStepAsync 汇总 review/recheck* 进度记录的 gaps）。
        var briefs = await run.Service.GetBriefsAsync(Caller, _bookId, "main", run.BatchId);
        var brief = Assert.Single(briefs);
        Assert.NotEmpty(brief.OpenIssues);
        Assert.Contains(brief.CoverageGaps, gap => gap == "revise-skipped:findings-unavailable");
        var completed = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
    }

    [Fact]
    public async Task Revise_ReportForAnotherChapter_SkipsInsteadOfApplyingWrongFindings()
    {
        var review = new ScriptedReviewService(
            snapshot => ScriptedReviewService.Report(
                "report-other-chapter", snapshot, NovelIds.ChapterDocumentId(2),
                snapshot.DocumentRevisions.GetValueOrDefault(NovelIds.ChapterDocumentId(1), 1),
                [
                    ScriptedReviewService.Finding("f-other", "report-other-chapter",
                        NovelIds.ChapterDocumentId(2), "body", 1, ChapterBody, "量杯比自动站多两毫米，正常。",
                        FindingKind.VerifiableConflict, FindingSeverity.Major, FindingStatus.Open,
                        "别的章节的冲突"),
                ]),
            recheck => throw new InvalidOperationException("复核不应被调用：修订已跳过"));

        _model
            .Reply(ModelEnvelopes.Plan("第1章：读雨量。"))
            .Reply(ChapterReply(ChapterBody));
        var run = await PrepareAsync(Proposal(1, 1), review);
        await run.Harness.RunAsync();

        Assert.DoesNotContain(_model.Calls,
            call => call.MemoKey.EndsWith(":revise0", StringComparison.Ordinal));
        using var revise = await ProgressBodyAsync(run.BatchId, 1, "revise0");
        Assert.Contains(StringArray(revise, "gaps"),
            gap => gap == "revise-skip-cause:review-report-mismatch");

        var brief = Assert.Single(
            await run.Service.GetBriefsAsync(Caller, _bookId, "main", run.BatchId));
        Assert.Contains(brief.CoverageGaps, gap => gap == "revise-skipped:findings-unavailable");
    }

    [Fact]
    public async Task Revise_ProgressWithoutReportId_SkipsAndRecordsGap()
    {
        // 审校服务在进度里没留报告 id（旧记录/别的 provider）：没有清单可读，绝不发修订调用。
        var review = new ScriptedReviewService(
            snapshot =>
            {
                var documentId = NovelIds.ChapterDocumentId(1);
                return ScriptedReviewService.Report(
                    string.Empty, snapshot, documentId, snapshot.DocumentRevisions[documentId],
                    [
                        ScriptedReviewService.Finding("f-required", string.Empty, documentId, "body",
                            snapshot.DocumentRevisions[documentId], ChapterBody, "量杯比自动站多两毫米，正常。",
                            FindingKind.VerifiableConflict, FindingSeverity.Major, FindingStatus.Open,
                            "必修：雨量读数判断自相矛盾"),
                    ]);
            },
            recheck => throw new InvalidOperationException("复核不应被调用：修订已跳过"));

        _model
            .Reply(ModelEnvelopes.Plan("第1章：读雨量。"))
            .Reply(ChapterReply(ChapterBody));
        var run = await PrepareAsync(Proposal(1, 1), review);
        await run.Harness.RunAsync();

        Assert.DoesNotContain(_model.Calls,
            call => call.MemoKey.EndsWith(":revise0", StringComparison.Ordinal));
        using var revise = await ProgressBodyAsync(run.BatchId, 1, "revise0");
        Assert.True(revise.RootElement.GetProperty("skipped").GetBoolean());
        Assert.Contains(StringArray(revise, "gaps"),
            gap => gap == "revise-skipped:findings-unavailable");
        Assert.Contains(StringArray(revise, "gaps"),
            gap => gap == "revise-skip-cause:review-report-missing:review");

        var brief = Assert.Single(
            await run.Service.GetBriefsAsync(Caller, _bookId, "main", run.BatchId));
        Assert.Contains(brief.CoverageGaps, gap => gap == "revise-skipped:findings-unavailable");
    }

    [Fact]
    public async Task Revise_RetryAfterOutcomeUnknown_RebuildsTheSamePromptByteForByte()
    {
        // 第一次 revise0 调用在 provider 边界崩溃（已发出的那次结果未知）；其余步骤正常返回。
        _model
            .Reply(ModelEnvelopes.Plan("第1章：读雨量。"))
            .Reply(ChapterReply(ChapterBody))
            .Reply("修订后的第1章正文");
        var crashing = new CrashOnceOnStepModel(_model, ":revise0");
        _reviewModel.Reply(ModelEnvelopes.Findings(
            NovelIds.ChapterDocumentId(1), "body", "照自动站的数抄，记录就是对的；照量杯的数抄，记录还是多的。"));
        _reviewModel.Reply("[]");

        var run = await PrepareAsync(Proposal(1, 1), _review, crashing);
        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await run.Harness.RunAsync());
        var firstPrompt = crashing.Calls.Single(
            call => call.MemoKey.EndsWith(":revise0", StringComparison.Ordinal));

        // 重新认领同一任务：memo 缺失且无裁决 ⇒ outcome-unknown，禁止静默重调。
        await run.Harness.RunAsync();
        var blocked = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Blocked, blocked.State);
        Assert.Equal(ProductionHoldReason.OutcomeUnknown, blocked.HoldReason);
        Assert.NotNull(blocked.PendingUnknownCall);

        // 人工裁决「确认未计费，重试」→ 恢复：重试路径必须重建出逐字节相同的提示。
        await run.Service.ResolveUnknownOutcomeAsync(
            "resolve-1", Caller, _bookId, "main", run.BatchId,
            blocked.PendingUnknownCall!.MemoKey, UnknownOutcomeResolution.RetryConfirmedUnbilled,
            adoption: null);
        var resumed = await ResumeAsync(run, _review, crashing);
        await resumed.RunAsync();

        var revisionCalls = crashing.Calls
            .Where(call => call.MemoKey.EndsWith(":revise0", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, revisionCalls.Length);
        Assert.Equal(firstPrompt.SystemPrompt, revisionCalls[1].SystemPrompt);
        Assert.Equal(firstPrompt.UserPrompt, revisionCalls[1].UserPrompt);
        Assert.Contains("必修项（触发本轮修订，逐条修掉）：",
            revisionCalls[1].UserPrompt, StringComparison.Ordinal);
        Assert.Contains("照量杯的数抄，记录还是多的。",
            revisionCalls[1].UserPrompt, StringComparison.Ordinal);

        var completed = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
    }

    /// <summary>
    /// 在指定步骤的 provider 边界「结果丢失」的模型替身：该次调用已经发生（记入
    /// <see cref="Calls"/>）但结果不可得，与真实崩溃窗口语义一致；其余步骤委托给内层脚本模型。
    /// </summary>
    private sealed class CrashOnceOnStepModel(INovelGenerationModel inner, string suffix)
        : INovelGenerationModel
    {
        private bool _crashed;

        public List<NovelGenerationRequest> Calls { get; } = [];

        public async ValueTask<string> GenerateAsync(
            NovelGenerationRequest request, CancellationToken cancellation = default)
        {
            if (!_crashed && request.MemoKey.EndsWith(suffix, StringComparison.Ordinal))
            {
                _crashed = true;
                Calls.Add(request);
                throw new SimulatedCrashException(
                    $"provider call {request.MemoKey} completed but the result was lost");
            }

            var text = await inner.GenerateAsync(request, cancellation);
            Calls.Add(request);
            return text;
        }
    }

    /// <summary>
    /// 可编排的审校替身：按快照造报告（为了让报告带证据引文，与真实入口一样把引文位置记进
    /// <see cref="NovelSourceRef"/>），并可按报告 id 读回。它只替掉「谁产出报告」，读回路径
    /// 与引擎读生产报告完全相同。
    /// </summary>
    private sealed class ScriptedReviewService : INovelReviewService
    {
        private readonly Func<NovelSnapshot, ReviewReport> _review;
        private readonly Func<NovelSnapshot, ReviewReport> _recheck;
        private readonly Dictionary<string, ReviewReport> _reports = new(StringComparer.Ordinal);
        private readonly bool _readFails;

        public ScriptedReviewService(
            Func<NovelSnapshot, ReviewReport> review,
            Func<NovelSnapshot, ReviewReport> recheck,
            bool readFails = false)
        {
            _review = review;
            _recheck = recheck;
            _readFails = readFails;
        }

        public NovelModelStatus ModelStatus => NovelModelStatus.AvailableOn("test", "scripted-review");

        public int ReviewCalls { get; private set; }

        public ValueTask<ReviewReport> ReviewAsync(
            string requestId, NovelCaller caller, ReviewRequest request,
            CancellationToken cancellation = default)
        {
            ReviewCalls++;
            var report = ReviewCalls == 1 ? _review(request.Snapshot) : _recheck(request.Snapshot);
            _reports[report.ReportId] = report;
            return ValueTask.FromResult(report);
        }

        public ValueTask<ReviewReport> GetReportAsync(
            NovelCaller caller, string bookId, string branchId, string reportId,
            CancellationToken cancellation = default)
        {
            if (_readFails || !_reports.TryGetValue(reportId, out var report))
            {
                throw new NovelException(NovelErrorCodes.NotFound, $"report {reportId} not found");
            }

            return ValueTask.FromResult(report);
        }

        public static ReviewReport Report(
            string reportId, NovelSnapshot snapshot, string documentId, long revision,
            IReadOnlyList<Finding> findings)
            => new(
                reportId, snapshot, [documentId], [], [new NovelDocumentRef(documentId, revision)],
                findings, "scripted coverage", [], "rules-test", "test/scripted", 1,
                ReviewCheckKinds.Default, null);

        public static Finding Finding(
            string id, string reportId, string documentId, string blockId, long revision,
            string blockText, string quote, FindingKind kind, FindingSeverity severity,
            FindingStatus status, string explanation)
            => new(
                id, reportId, kind, severity,
                [
                    new NovelSourceRef(
                        documentId, blockId, revision,
                        new NovelSourceSpan(blockText.IndexOf(quote, StringComparison.Ordinal), quote.Length),
                        NovelHash.Sha256Hex(quote)),
                ],
                explanation, [], status);
    }
}
