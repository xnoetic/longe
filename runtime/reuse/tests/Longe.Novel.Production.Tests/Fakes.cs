using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Longe.Llm;
using Longe.Novel.Production;
using Longe.Novel.Review;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// 确定性脚本模型：按调用顺序返回预置回复，记录每次请求（memoKey/prompt），
/// 并支持在调用边界注入异常（模拟外部调用失败）。不产生任何真实付费调用。
/// </summary>
public sealed class ScriptedGenerationModel : INovelGenerationModel
{
    private readonly Queue<string> _replies = new();
    private readonly Queue<Exception> _failures = new();

    /// <summary>已发生的调用（按顺序）。</summary>
    public List<NovelGenerationRequest> Calls { get; } = [];

    /// <summary>成功返回的调用数。</summary>
    public int CompletedCalls { get; private set; }

    /// <summary>为 true 时，下一次调用已真实发生（记入 Calls/CompletedCalls）但结果丢失（崩溃窗口）。</summary>
    public bool LoseNextResult { get; set; }

    /// <summary>队列一条成功回复。</summary>
    public ScriptedGenerationModel Reply(string json)
    {
        _replies.Enqueue(json);
        return this;
    }

    /// <summary>队列一次调用失败（在调用点抛出，模拟 provider 报错）。</summary>
    public ScriptedGenerationModel Fail(Exception failure)
    {
        _failures.Enqueue(failure);
        return this;
    }

    /// <inheritdoc />
    public ValueTask<string> GenerateAsync(
        NovelGenerationRequest request, CancellationToken cancellation = default)
    {
        Calls.Add(request);
        if (LoseNextResult)
        {
            LoseNextResult = false;
            CompletedCalls++;
            throw new SimulatedCrashException($"provider call {request.MemoKey} completed but result was lost");
        }

        if (_failures.Count > 0)
        {
            throw _failures.Dequeue();
        }

        if (_replies.Count == 0)
        {
            throw new InvalidOperationException(
                $"no scripted reply left for '{request.MemoKey}' (call #{Calls.Count})");
        }

        CompletedCalls++;
        return ValueTask.FromResult(_replies.Dequeue());
    }
}

/// <summary>捕获派发参数的 <see cref="ILlmClient"/> 替身：断言路由/模型/上限确实透传。</summary>
public sealed class CapturingLlmClient(string text = "ok") : ILlmClient
{
    /// <summary>最后一次一调用式请求的选项快照。</summary>
    public ChatOptions? LastOptions { get; private set; }

    /// <summary>最后一次请求的消息。</summary>
    public IReadOnlyList<ChatMessage> LastMessages { get; private set; } = [];

    /// <summary>一调用式请求次数（流式调用为 0）。</summary>
    public int ResponseCalls { get; private set; }

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ResponseCalls++;
        LastMessages = [.. messages];
        LastOptions = options;
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    /// <inheritdoc />
    public object? GetService(Type type, object? key = null)
        => type.IsInstanceOfType(this) ? this : null;

    /// <inheritdoc />
    public void Dispose()
    {
    }
}

/// <summary>N06/N07 测试用的模型输出信封构造器（与 provider 的解析约定一致）。</summary>
public static class ModelEnvelopes
{
    /// <summary>三个可比较候选概念的 JSON 数组。</summary>
    public static string Concepts()
        => JsonSerializer.Serialize(new[]
        {
            new
            {
                title = "雪落长街",
                storyPromise = "一个替人送终的年轻人被卷进整座城的旧案。",
                protagonist = "沈砚",
                desireGap = "想洗清父亲污名，却必须替仇人做事。",
                coreConflict = "真相与养育之恩互斥。",
                sustainMechanism = "每章一桩旧案线索 + 一位故人立场翻转",
                minimalWorldRules = new[] { "冬城入夜后无人上街", "送终人有查验尸身的权力" },
                firstThreeChapters = new[] { "替一名不该死的人收尸", "尸身手里的半页账册", "被巡城司盯上" },
                openingSample = "雪落长街，第一具尸首不是活人送来的。",
                longTermRisks = new[] { "线索密度过高会压垮节奏" },
                rationale = "悬疑推进与人物羁绊同频。",
            },
            new
            {
                title = "山海食肆",
                storyPromise = "一个做饭的人靠菜谱收留山海异兽。",
                protagonist = "陆七",
                desireGap = "想守住食肆，却没有能上灶的手艺。",
                coreConflict = "异兽与人市的规矩冲突。",
                sustainMechanism = "一菜一客，一客一段旧事",
                minimalWorldRules = new[] { "异兽不得入人市" },
                firstThreeChapters = new[] { "用一碗面换来一个打手", "人市巡查", "第一桌客人" },
                openingSample = "锅里水开了，门口那只狐狸才敢进门。",
                longTermRisks = new[] { "单元剧结构容易失去主线" },
                rationale = "轻口感与长期经营感兼容。",
            },
            new
            {
                title = "系统不批假",
                storyPromise = "一个人被迫替系统打工换假期。",
                protagonist = "顾行",
                desireGap = "只想要一天不被打扰的休息。",
                coreConflict = "系统的 KPI 和人的底线冲突。",
                sustainMechanism = "一任务一规则漏洞",
                minimalWorldRules = new[] { "任务失败扣除寿命" },
                firstThreeChapters = new[] { "第一个强制任务", "规则漏洞", "被系统标记" },
                openingSample = "凌晨三点，系统弹出第七个任务。",
                longTermRisks = new[] { "金手指过强会失去张力" },
                rationale = "强钩子快节奏。",
            },
        });

    /// <summary>
    /// 三个候选的章纲里**带主角姓名**的 JSON 数组（#1119 混搭选向的姓名一致性回归夹具）。
    /// 每个候选的 <c>firstThreeChapters</c> 都写自己的主角姓名，其中一章不提姓名，
    /// 用来钉住“只替换姓名、不改写事件”。内容是手写的合成样例，模仿早先一次真实试跑里
    /// 候选概念的形态（base 候选的故事承诺里不写姓名）。
    /// </summary>
    /// <param name="unnamedTargetProtagonist">把第二个候选的主角描述换成无法可靠取名的一段话。</param>
    public static string NamedConcepts(bool unnamedTargetProtagonist = false)
        => JsonSerializer.Serialize(new[]
        {
            new
            {
                title = "风眼",
                storyPromise = "一个刚上岛的年轻观测员，在台风季里学会把每一条记录当成对别人的承诺。",
                protagonist = "苏禾，24岁，刚分到海岛气象站的观测员，做事认真，从没见过真正的台风。",
                desireGap = "她想证明自己能独立守夜，也盼着老观测员有一天叫对她的名字。",
                coreConflict = "台风逼近时，自动站和人工读数出现分歧，她必须决定上报哪一个。",
                sustainMechanism = "一次观测推动一章，记录本越写越厚",
                minimalWorldRules = new[] { "岛上只有一座气象站和一个码头，故事在一个台风季里讲完。" },
                firstThreeChapters = new[]
                {
                    "第一章：苏禾在码头上接过站长递来的一本旧记录册。",
                    "第二章：她第一次独自值夜班，发现量杯的读数比自动站多出一截。",
                    "第三章：补给船晚到三天，苏禾在比对旧记录时发现有一页被人撕掉。",
                },
                openingSample = "风从百叶箱的缝里灌进来，苏禾按住了记录册。",
                longTermRisks = new[] { "台风一场接一场，读者可能觉得每章都差不多" },
                rationale = "让每次观测都推着人物关系往前走。",
            },
            new
            {
                title = "夜班记录",
                storyPromise = "一个守岛十年的观测员，在站点撤人前的最后一季，把一本旧记录交给新人。",
                protagonist = unnamedTargetProtagonist
                    ? "一位不肯报出名字的码头调度员，暂住在站里帮忙。"
                    : "程屿，31岁，海岛气象站的老观测员，站点即将撤人。",
                desireGap = "他想把站里十年的记录交给可靠的人，让离岛之后的日子还有个交代。",
                coreConflict = "站点年底撤人，程屿必须决定把记录交给谁。",
                sustainMechanism = "旧记录一页页翻过去，故事跟着往前走",
                minimalWorldRules = new[] { "站点年底撤人，这个日期不会改。" },
                firstThreeChapters = new[]
                {
                    "第一章：程屿在交班时把一本旧记录本塞进抽屉。",
                    "第二章：程屿发现新来的观测员在翻那本记录。",
                    "第三章：补给船因大风停航，程屿被困在岛上。",
                },
                openingSample = "程屿把最后一页记录抄完，窗外刚透出亮光。",
                longTermRisks = new[] { "人物过于沉默会让叙事发闷" },
                rationale = "用一个要离开的人写坚守。",
            },
            new
            {
                title = "潮间带",
                storyPromise = "一个码头调度员在潮汐和船期之间安排岛上所有人的来去。",
                protagonist = "陶青，28岁，码头调度员，记得每一班船的时间。",
                desireGap = "她想离开这座岛，又放不下需要她排船的人。",
                coreConflict = "一次排错的船期让陶青不得不面对岛上的人。",
                sustainMechanism = "潮汐表上的一行就是一章",
                minimalWorldRules = new[] { "涨潮时大船才能靠岸，退潮后只剩小艇。" },
                firstThreeChapters = new[]
                {
                    "第一章：陶青在潮汐表上圈出这个月最低的一次潮位。",
                    "第二章：陶青接到一位老人搭船看病的请求。",
                    "第三章：电台里传来补给船晚点的消息。",
                },
                openingSample = "潮水退到第三根桩子时，陶青关掉了调度室的灯。",
                longTermRisks = new[] { "调度细节可能过于专业" },
                rationale = "用潮汐给全篇定节奏。",
            },
        });

    /// <summary>
    /// #1125：base 候选的 <c>storyPromise</c> 里也写着主角姓名（早先一次真实试跑里，契约硬约束的
    /// 「故事承诺」就写着 base 候选主角的姓名）。混搭选向后它与人物小传各写一个主角，
    /// 于是硬约束与种子/小传冲突。内容是手写的合成样例。
    /// </summary>
    /// <param name="sameProtagonistName">第二个候选的主角与 base 候选同名（走“同名不替换”分支）。</param>
    /// <param name="unnamedTargetProtagonist">把第二个候选的主角描述换成无法可靠取名的一段话。</param>
    /// <param name="roleWordProtagonist">
    /// base 候选的主角描述以职业词开头（姓名提取会拿到「观测员」），但章纲里用的仍是真名「苏禾」——
    /// 用来钉住“核心承诺只在 base 候选自己的章纲确实把该片段当姓名用时才替换”。
    /// </param>
    /// <param name="adoptedNameContainsBaseName">
    /// 第二个候选的主角名包含 base 主角名（「苏禾安」对「苏禾」）——枚举 ordinal 替换会把旧名留在
    /// 新名里，用来钉住“替换后仍残留旧名就不替换”。
    /// </param>
    public static string PromiseNamedConcepts(
        bool sameProtagonistName = false, bool unnamedTargetProtagonist = false,
        bool roleWordProtagonist = false, bool adoptedNameContainsBaseName = false)
        => JsonSerializer.Serialize(new[]
        {
            new
            {
                title = "风眼",
                storyPromise = roleWordProtagonist
                    ? "观测员守着一座海岛气象站熬过整个台风季，逐日学会对每一条记录负责。"
                    : "观测员苏禾守着一座海岛气象站熬过整个台风季，逐日学会对每一条记录负责。",
                protagonist = roleWordProtagonist
                    ? "观测员，24岁，刚分到海岛气象站，做事认真，从没见过真正的台风。"
                    : "苏禾，24岁，刚分到海岛气象站的观测员，做事认真，从没见过真正的台风。",
                desireGap = "她想证明自己能独立守夜，也盼着老观测员有一天叫对她的名字。",
                coreConflict = "台风逼近时，自动站和人工读数出现分歧，她必须决定上报哪一个。",
                sustainMechanism = "一次观测推动一章，记录本越写越厚",
                minimalWorldRules = new[] { "岛上只有一座气象站和一个码头，故事在一个台风季里讲完。" },
                firstThreeChapters = new[]
                {
                    "第一章：苏禾在码头上接过站长递来的一本旧记录册。",
                    "第二章：她第一次独自值夜班，发现量杯的读数比自动站多出一截。",
                    "第三章：苏禾在比对旧记录时发现有一页被人撕掉。",
                },
                openingSample = "风从百叶箱的缝里灌进来，苏禾按住了记录册。",
                longTermRisks = new[] { "台风一场接一场，读者可能觉得每章都差不多" },
                rationale = "让每次观测都推着人物关系往前走。",
            },
            new
            {
                title = "夜班记录",
                storyPromise = sameProtagonistName
                    ? "老观测员苏禾在站点撤人前的最后一季，把一本旧记录交给新人。"
                    : "老观测员程屿在站点撤人前的最后一季，把一本旧记录交给新人。",
                protagonist = unnamedTargetProtagonist
                    ? "一位不肯报出名字的码头调度员，暂住在站里帮忙。"
                    : sameProtagonistName
                        ? "苏禾，31岁，海岛气象站的老观测员，站点即将撤人。"
                        : adoptedNameContainsBaseName
                            ? "苏禾安，31岁，海岛气象站的老观测员，站点即将撤人。"
                            : "程屿，31岁，海岛气象站的老观测员，站点即将撤人。",
                desireGap = "他想把站里十年的记录交给可靠的人，让离岛之后的日子还有个交代。",
                coreConflict = "站点年底撤人，他必须决定把记录交给谁。",
                sustainMechanism = "旧记录一页页翻过去，故事跟着往前走",
                minimalWorldRules = new[] { "站点年底撤人，这个日期不会改。" },
                firstThreeChapters = new[]
                {
                    "第一章：他在交班时把一本旧记录本塞进抽屉。",
                    "第二章：他发现新来的观测员在翻那本记录。",
                    "第三章：补给船因大风停航，他被困在岛上。",
                },
                openingSample = "他把最后一页记录抄完，窗外刚透出亮光。",
                longTermRisks = new[] { "人物过于沉默会让叙事发闷" },
                rationale = "用一个要离开的人写坚守。",
            },
            new
            {
                title = "潮间带",
                storyPromise = "一个码头调度员在潮汐和船期之间安排岛上所有人的来去。",
                protagonist = "陶青，28岁，码头调度员，记得每一班船的时间。",
                desireGap = "她想离开这座岛，又放不下需要她排船的人。",
                coreConflict = "一次排错的船期让她不得不面对岛上的人。",
                sustainMechanism = "潮汐表上的一行就是一章",
                minimalWorldRules = new[] { "涨潮时大船才能靠岸，退潮后只剩小艇。" },
                firstThreeChapters = new[]
                {
                    "第一章：她在潮汐表上圈出这个月最低的一次潮位。",
                    "第二章：她接到一位老人搭船看病的请求。",
                    "第三章：电台里传来补给船晚点的消息。",
                },
                openingSample = "潮水退到第三根桩子时，她关掉了调度室的灯。",
                longTermRisks = new[] { "调度细节可能过于专业" },
                rationale = "用潮汐给全篇定节奏。",
            },
        });

    /// <summary>
    /// #1125：候选的 <c>firstThreeChapters</c> 是空数组的 JSON（解析器对缺字段同样给 <c>[]</c>），
    /// 用来钉住“空种子也走单条兜底”，而不是渲染出一个没有条目的标题。
    /// </summary>
    public static string ConceptsWithoutTrialChapters()
        => JsonSerializer.Serialize(new[]
        {
            new
            {
                title = "雪落长街",
                storyPromise = "一个替人送终的年轻人被卷进整座城的旧案。",
                protagonist = "沈砚",
                desireGap = "想洗清父亲污名，却必须替仇人做事。",
                coreConflict = "真相与养育之恩互斥。",
                sustainMechanism = "每章一桩旧案线索 + 一位故人立场翻转",
                minimalWorldRules = new[] { "冬城入夜后无人上街" },
                firstThreeChapters = Array.Empty<string>(),
                openingSample = "雪落长街，第一具尸首不是活人送来的。",
                longTermRisks = new[] { "线索密度过高会压垮节奏" },
                rationale = "悬疑推进与人物羁绊同频。",
            },
            new
            {
                title = "山海食肆",
                storyPromise = "一个做饭的人靠菜谱收留山海异兽。",
                protagonist = "陆七",
                desireGap = "想守住食肆，却没有能上灶的手艺。",
                coreConflict = "异兽与人市的规矩冲突。",
                sustainMechanism = "一菜一客，一客一段旧事",
                minimalWorldRules = new[] { "异兽不得入人市" },
                firstThreeChapters = Array.Empty<string>(),
                openingSample = "锅里水开了，门口那只狐狸才敢进门。",
                longTermRisks = new[] { "单元剧结构容易失去主线" },
                rationale = "轻口感与长期经营感兼容。",
            },
        });

    /// <summary>单条章纲 JSON。</summary>
    public static string Plan(string body = "本章推进旧案线索。")
        => JsonSerializer.Serialize(new { plan = body });

    /// <summary>章节正文信封（N07 draft 步骤约定）。</summary>
    public static string Chapter(string title = "第一章", string body = "正文第一段。")
        => JsonSerializer.Serialize(new
        {
            title,
            bodyMarkdown = body,
            plotChanges = new[] { "主角接下委托" },
            characterChanges = new[] { "沈砚欠下人情" },
            coverageGaps = Array.Empty<string>(),
            nextChapterPlan = "追查半页账册",
        });

    /// <summary>分支推演信封（N06 ProposeVariant 约定）。</summary>
    public static string Variant(string prefix = "分支")
        => JsonSerializer.Serialize(new
        {
            plannedEvents = new[] { $"{prefix}：主角提前遇到旧敌" },
            immediateConsequences = new[] { $"{prefix}：第 3 章提前翻脸" },
            longTermConsequences = new[] { $"{prefix}：旧案线在第 12 章闭合" },
            characterMotivations = new[] { $"{prefix}：主角动机从自保转为复仇" },
            manuscriptChanges = new[] { "volume-outline" },
            requiredForeshadowing = new[] { $"{prefix}：前半埋下信物" },
            uncertainAssumptions = new[] { $"{prefix}：假定旧敌仍活着" },
        });

    /// <summary>审校发现数组（N09 审校约定）。</summary>
    public static string Findings(string documentId, string blockId, string quote, string kind = "verifiable-conflict")
        => JsonSerializer.Serialize(new[]
        {
            new
            {
                documentId,
                kind,
                severity = "major",
                explanation = "与已提交设定冲突",
                evidence = new[] { new { documentId, blockId, quote } },
            },
        });
}

/// <summary>
/// 记录式审校服务（#1121 批次请求类别与「文风发现不触发 needsRevision」用）：
/// 不调用任何模型，按预置发现返回报告，并把每次 <see cref="ReviewAsync"/> 的请求记下来。
/// </summary>
public sealed class RecordingReviewService : INovelReviewService
{
    private readonly IReadOnlyList<Finding> _findings;

    /// <summary>构造。</summary>
    /// <param name="findings">每次审校都要报告的发现。</param>
    /// <param name="available">模型是否可用。</param>
    public RecordingReviewService(
        IReadOnlyList<Finding>? findings = null, bool available = true)
    {
        _findings = findings ?? [];
        ModelStatus = available
            ? NovelModelStatus.AvailableOn("test", "review")
            : NovelModelStatus.Unavailable("no-model");
    }

    /// <summary>收到的审校请求（按顺序）。</summary>
    public List<ReviewRequest> Requests { get; } = [];

    /// <inheritdoc />
    public NovelModelStatus ModelStatus { get; }

    /// <inheritdoc />
    public ValueTask<ReviewReport> ReviewAsync(
        string requestId, NovelCaller caller,
        ReviewRequest request, CancellationToken cancellation = default)
    {
        Requests.Add(request);
        var report = new ReviewReport(
            $"report-{requestId}",
            request.Snapshot,
            [.. request.ScopeDocumentIds],
            [],
            [],
            _findings,
            "测试用审校报告",
            [],
            "rules-1",
            "test/review",
            ModelCalls: 1,
            CheckedKinds: [.. request.CheckKinds],
            Baselines: new Longe.Novel.Core.NovelBaselineDependency(
                request.Snapshot.CanonRevision, request.Snapshot.IntentRevision));
        return ValueTask.FromResult(report);
    }

    /// <inheritdoc />
    public ValueTask<ReviewReport> GetReportAsync(
        NovelCaller caller, string bookId, string branchId, string reportId,
        CancellationToken cancellation = default)
        => throw new NotSupportedException("测试用审校服务不保存报告");
}
