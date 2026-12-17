using System.Text.Json;
using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// #1121 起草/章纲/修订的系统提示必须有可执行的文风约束。
///
/// <para>
/// 真实试写（M58 <c>7339d816b</c>）的文风毛病是“AI 腔重、细节过多、囋嗦”：每段以物件或轻响收尾、
/// 每个动作配微观细节、「了一下」套语、象征重复点破、只有镜头没有人、短句堆叠、对白回声。
/// 这里钉住三件事：起草与修订的系统提示都带同一份文风约束；章纲提示明令不许给正文立文风戒律
/// （章纲在上下文包里被当作者意图读，写进去的“不写内心”会被起草模型当成作者要求执行）；
/// 原有的字段契约文字（含 #1120 的“不以章标题开头”）逐字仍在。
/// </para>
/// </summary>
public sealed class NovelBatchProseStylePromptTests : IAsyncLifetime
{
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

    private BatchProposal Proposal()
        => new(
            _bookId, "main", _planRevision, _contractRevision,
            [
                new NovelDocumentRef("volume-outline", _planRevision),
                new NovelDocumentRef("creative-contract", _contractRevision),
            ],
            1, 1,
            new ProductionBudget(8, MaxRepairRounds: 1),
            new ProductionStopConditions(StopOnHardConflict: false),
            PovEntityId: "shen-yan",
            ContextTokenBudget: 6000);

    private async Task<DurableTaskHarness> PrepareAsync()
    {
        var durable = new RecordingDurableTasks();
        var service = new NovelProductionService(
            _fixture.Store,
            () => durable,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => _review,
            () => _context,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("batch-1-approve", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync("batch-1-start", Caller, _bookId, "main", batch.BatchId);
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                _fixture.Store,
                () => _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => _review,
                () => _context),
            taskId: taskId);
        harness.WithInput(durable.Creates[^1].Input);
        return harness;
    }

    private static string ChapterReply(string body)
        => JsonSerializer.Serialize(new
        {
            title = "第一章 换班",
            bodyMarkdown = body,
            plotChanges = new[] { "接下委托" },
            characterChanges = new[] { "林昭开始怀疑" },
            coverageGaps = Array.Empty<string>(),
            nextChapterPlan = "第二只表",
        });

    /// <summary>文风约束里必须在起草/修订系统提示出现的判据（模型能照做的正面说法）。</summary>
    private static readonly string[] StyleClauses =
    [
        "文风要求",
        "细节少而准",
        "同一个细节、同一类声响不重复写",
        "不给每个动作都配一个微观描写",
        "不要每段都用一个物件、一声轻响或一个定格动作收尾",
        "象征和情绪已经由情节与动作表达出来的，不再点破",
        "写出视角人物的念头、判断与犹豫",
        "长短句交替",
        "少用「了一下」「顿了顿」",
        "对白里答话不要机械重复问话",
        "不等于删掉人物内心、只写外部动作",
    ];

    [Fact]
    public async Task DraftAndReviseSystemPrompts_CarryTheSameProseStyleGuidance()
    {
        _model
            .Reply(ModelEnvelopes.Plan("第1章：换班。"))
            .Reply(ChapterReply("老魏把量杯推过来。\n\n苏禾想起第一次值夜时他也这样推过。"))
            .Reply("修订后的正文");
        // 审校报一条 major 硬冲突，逼出 revise0（同一份文风约束也要在修订提示里）。
        _reviewModel.Reply(ModelEnvelopes.Findings(
            NovelIds.ChapterDocumentId(1), "body", "老魏把量杯推过来。"));
        _reviewModel.Reply("[]");

        var harness = await PrepareAsync();
        await harness.RunAsync();

        var draft = _model.Calls.Single(
            call => call.MemoKey.EndsWith(":draft", StringComparison.Ordinal));
        foreach (var clause in StyleClauses)
        {
            Assert.Contains(clause, draft.SystemPrompt, StringComparison.Ordinal);
        }

        var revise = _model.Calls.Single(
            call => call.MemoKey.EndsWith(":revise0", StringComparison.Ordinal));
        foreach (var clause in StyleClauses)
        {
            Assert.Contains(clause, revise.SystemPrompt, StringComparison.Ordinal);
        }

        // 受控修订的额外约束（#1123）：最小改动、不动无关段落、不新增设定。
        Assert.Contains("最小改动", revise.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("不新增设定", revise.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("不以章标题开头", revise.SystemPrompt, StringComparison.Ordinal);

        // 起草系统提示保留 #1120 的正文约束与字段契约。
        Assert.Contains("bodyMarkdown 只写本章正文，不要以章标题开头", draft.SystemPrompt,
            StringComparison.Ordinal);
        Assert.Contains("plotChanges/characterChanges/coverageGaps 是字符串数组", draft.SystemPrompt,
            StringComparison.Ordinal);

        // 默认风格词不得作为文风约束出现（它们会把正文推向表演克制）。
        Assert.DoesNotContain("克制、具体、短句", draft.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlanSystemPrompt_ForbidsStyleRulesInTheOutlineAndKeepsFieldContracts()
    {
        _model.Reply(ModelEnvelopes.Plan("第1章：换班。")).Reply(ChapterReply("正文。"));
        _reviewModel.Reply("[]");

        var harness = await PrepareAsync();
        await harness.RunAsync();

        var plan = _model.Calls.Single(
            call => call.MemoKey.EndsWith(":plan", StringComparison.Ordinal));
        Assert.Contains("章纲只写本章要发生的事、人物动机与信息披露顺序", plan.SystemPrompt,
            StringComparison.Ordinal);
        Assert.Contains("不要在章纲里给正文规定文风戒律", plan.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("文风以作者原话为准", plan.SystemPrompt, StringComparison.Ordinal);

        // 原字段契约文字逐字保留（方向关卡的全部依据都来自这两段契约）。
        Assert.Contains("directionImpact 取 \"none\"、\"minor\" 或 \"major\"（缺省视为 none）",
            plan.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("directionNotes 是字符串数组，逐条说明你改变了什么、为什么。",
            plan.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("字段类型：plan 是字符串（本章章纲正文）；events 是字符串数组（本章事件，逐条）。",
            plan.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("只输出 JSON，不要解释。", plan.SystemPrompt, StringComparison.Ordinal);

        // 章纲提示不塞整份正文文风约束（那会让策划按文风写章纲，而不是按事件）。
        Assert.DoesNotContain("文风要求（正文与修订都适用）", plan.SystemPrompt, StringComparison.Ordinal);
    }
}
