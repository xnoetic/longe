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
    /// 用来钉住“只替换姓名、不改写事件”。
    /// </summary>
    /// <param name="unnamedTargetProtagonist">把第二个候选的主角描述换成无法可靠取名的一段话。</param>
    public static string NamedConcepts(bool unnamedTargetProtagonist = false)
        => JsonSerializer.Serialize(new[]
        {
            new
            {
                title = "游丝",
                storyPromise = "一个在旧商场修表的中年人借旧表的拆洗靠近父亲沉默的晚年。",
                protagonist = "陈默，43岁，旧商场钟表维修摊主，离婚后独自带女儿。",
                desireGap = "他想让父亲签下老房腾退协议，实际等的是父亲承认他的手艺。",
                coreConflict = "老房腾退期限逼近，父亲用一只反复送修的旧怀表拖延答复。",
                sustainMechanism = "每章围绕一只表或一个维修工序推进",
                minimalWorldRules = new[] { "现实城市，线性时间，六周内结束。" },
                firstThreeChapters = new[]
                {
                    "第一章：陈默在商场摊位上接到父亲递来的上海牌旧表。",
                    "第二章：他把表送去父亲家试戴，发现父亲每天仍给表上发条。",
                    "第三章：一个客户拿来同型号上海表换电池，陈默在比对机芯时发现摆轮被人为调慢。",
                },
                openingSample = "午后三点，陈默把放大镜卡在右眼。",
                longTermRisks = new[] { "七只表的结构容易重复" },
                rationale = "修表工序作叙事节拍。",
            },
            new
            {
                title = "慢十五秒",
                storyPromise = "一个修表师回到父亲的老屋，围绕一口每天慢十五秒的挂钟校准彼此。",
                protagonist = unnamedTargetProtagonist
                    ? "一位不愿透露姓名的钟表行技师，回老屋暂住并照顾父亲。"
                    : "林致远，38岁，市区钟表行技师，婚期将近。",
                desireGap = "他想把父亲接到新家、把老屋挂钟调准，让生活回到可计划的秩序里。",
                coreConflict = "父亲术后需要人照顾，林致远计划卖老屋换电梯房。",
                sustainMechanism = "每章以一次校时记录开头",
                minimalWorldRules = new[] { "现实城市，术后康复四周内推进。" },
                firstThreeChapters = new[]
                {
                    "第一章：林致远回老屋照顾术后父亲，发现挂钟每天慢十五秒。",
                    "第二章：林致远去钟表行处理一只走时故障的怀表。",
                    "第三章：婚房首付期限逼近，林致远带父亲看电梯房。",
                },
                openingSample = "林致远进门时，老屋挂钟敲了七下。",
                longTermRisks = new[] { "慢十五秒的象征反复解释会刻意" },
                rationale = "用可量化细节统摄全篇。",
            },
            new
            {
                title = "表把",
                storyPromise = "一个修表师接到父亲送来的一只女式旧表，被迫面对父亲准备再婚的决定。",
                protagonist = "许砚，36岁，街角修表铺店主，手艺精细。",
                desireGap = "他希望父亲继续维持母亲在世时的生活秩序。",
                coreConflict = "父亲计划登记再婚，请许砚修好一只女式旧表作为礼物。",
                sustainMechanism = "每章聚焦一个维修环节和一次婚礼筹备",
                minimalWorldRules = new[] { "现实城市，初春到清明前后共六周。" },
                firstThreeChapters = new[]
                {
                    "第一章：父亲拿来一只断带歪把的女式梅花表，许砚先量了表把尺寸。",
                    "第二章：许砚去配件市场找同型号表把。",
                    "第三章：周日家宴上，父亲拿出请柬让许砚写宾客名单。",
                },
                openingSample = "父亲把一只女式梅花表放在柜台上。",
                longTermRisks = new[] { "再婚题材容易滑向伦理争吵" },
                rationale = "把和解的阻力换成父亲要再婚。",
            },
        });

    /// <summary>
    /// #1125：base 候选的 <c>storyPromise</c> 里也写着主角姓名（真实试写里契约硬约束
    /// 「故事承诺：省城修表师林默回老城……」正是这一形态）。混搭选向后它与人物小传各写一个主角，
    /// 于是硬约束与种子/小传冲突。
    /// </summary>
    /// <param name="sameProtagonistName">第二个候选的主角与 base 候选同名（走“同名不替换”分支）。</param>
    /// <param name="unnamedTargetProtagonist">把第二个候选的主角描述换成无法可靠取名的一段话。</param>
    /// <param name="roleWordProtagonist">
    /// base 候选的主角描述以职业词开头（姓名提取会拿到「修表师」），但章纲里用的仍是真名「陈默」——
    /// 用来钉住“核心承诺只在 base 候选自己的章纲确实把该片段当姓名用时才替换”。
    /// </param>
    /// <param name="adoptedNameContainsBaseName">
    /// 第二个候选的主角名包含 base 主角名（「陈默声」对「陈默」）——枚举 ordinal 替换会把旧名留在
    /// 新名里，用来钉住“替换后仍残留旧名就不替换”。
    /// </param>
    public static string PromiseNamedConcepts(
        bool sameProtagonistName = false, bool unnamedTargetProtagonist = false,
        bool roleWordProtagonist = false, bool adoptedNameContainsBaseName = false)
        => JsonSerializer.Serialize(new[]
        {
            new
            {
                title = "游丝",
                storyPromise = roleWordProtagonist
                    ? "修表师借七只旧表的拆洗与校准，逐日靠近父亲沉默的晚年。"
                    : "修表师陈默借七只旧表的拆洗与校准，逐日靠近父亲沉默的晚年。",
                protagonist = roleWordProtagonist
                    ? "修表师，43岁，旧商场钟表维修摊主，离婚后独自带女儿。"
                    : "陈默，43岁，旧商场钟表维修摊主，离婚后独自带女儿。",
                desireGap = "他想让父亲签下老房腾退协议，实际等的是父亲承认他的手艺。",
                coreConflict = "老房腾退期限逼近，父亲用一只反复送修的旧怀表拖延答复。",
                sustainMechanism = "每章围绕一只表或一个维修工序推进",
                minimalWorldRules = new[] { "现实城市，线性时间，六周内结束。" },
                firstThreeChapters = new[]
                {
                    "第一章：陈默在商场摊位上接到父亲递来的上海牌旧表。",
                    "第二章：他把表送去父亲家试戴，发现父亲每天仍给表上发条。",
                    "第三章：陈默在比对机芯时发现摆轮被人为调慢。",
                },
                openingSample = "午后三点，陈默把放大镜卡在右眼。",
                longTermRisks = new[] { "七只表的结构容易重复" },
                rationale = "修表工序作叙事节拍。",
            },
            new
            {
                title = "慢十五秒",
                storyPromise = sameProtagonistName
                    ? "修表师陈默回到父亲的老屋，围绕一口每天慢十五秒的挂钟校准彼此。"
                    : "修表师林致远回到父亲的老屋，围绕一口每天慢十五秒的挂钟校准彼此。",
                protagonist = unnamedTargetProtagonist
                    ? "一位不愿透露姓名的钟表行技师，回老屋暂住并照顾父亲。"
                    : sameProtagonistName
                        ? "陈默，38岁，市区钟表行技师，婚期将近。"
                        : adoptedNameContainsBaseName
                            ? "陈默声，38岁，市区钟表行技师，婚期将近。"
                            : "林致远，38岁，市区钟表行技师，婚期将近。",
                desireGap = "他想把父亲接到新家、把老屋挂钟调准，让生活回到可计划的秩序里。",
                coreConflict = "父亲术后需要人照顾，他计划卖老屋换电梯房。",
                sustainMechanism = "每章以一次校时记录开头",
                minimalWorldRules = new[] { "现实城市，术后康复四周内推进。" },
                firstThreeChapters = new[]
                {
                    "第一章：他回老屋照顾术后父亲，发现挂钟每天慢十五秒。",
                    "第二章：他去钟表行处理一只走时故障的怀表。",
                    "第三章：婚房首付期限逼近，他带父亲看电梯房。",
                },
                openingSample = "他进门时，老屋挂钟敲了七下。",
                longTermRisks = new[] { "慢十五秒的象征反复解释会刻意" },
                rationale = "用可量化细节统摄全篇。",
            },
            new
            {
                title = "表把",
                storyPromise = "一个修表师接到父亲送来的一只女式旧表，被迫面对父亲准备再婚的决定。",
                protagonist = "许砚，36岁，街角修表铺店主，手艺精细。",
                desireGap = "他希望父亲继续维持母亲在世时的生活秩序。",
                coreConflict = "父亲计划登记再婚，请他修好一只女式旧表作为礼物。",
                sustainMechanism = "每章聚焦一个维修环节和一次婚礼筹备",
                minimalWorldRules = new[] { "现实城市，初春到清明前后共六周。" },
                firstThreeChapters = new[]
                {
                    "第一章：父亲拿来一只断带歪把的女式梅花表。",
                    "第二章：他去配件市场找同型号表把。",
                    "第三章：周日家宴上，父亲拿出请柬让他写宾客名单。",
                },
                openingSample = "父亲把一只女式梅花表放在柜台上。",
                longTermRisks = new[] { "再婚题材容易滑向伦理争吵" },
                rationale = "把和解的阻力换成父亲要再婚。",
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
