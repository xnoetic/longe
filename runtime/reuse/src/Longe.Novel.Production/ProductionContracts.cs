namespace Longe.Novel.Production;

using Longe.Novel.Context;
using Longe.Novel.Core;

/// <summary>生产批次状态（#1049）。</summary>
public enum ProductionBatchState
{
    /// <summary>已提案待批准。</summary>
    Proposed,

    /// <summary>已批准待启动。</summary>
    Approved,

    /// <summary>运行中。</summary>
    Running,

    /// <summary>暂停（可恢复）。</summary>
    Paused,

    /// <summary>阻塞（需人工/操作处置，如 outcome-unknown）。</summary>
    Blocked,

    /// <summary>本批合同产物完成（不等于全书一致或质量达标）。</summary>
    Completed,

    /// <summary>取消（保留已成稿与成本账）。</summary>
    Cancelled,
}

/// <summary>暂停/阻塞原因。</summary>
public enum ProductionHoldReason
{
    /// <summary>读集过期（依赖文档被修改，需重取上下文/计划）。</summary>
    StaleContext,

    /// <summary>外部调用结果未知（崩溃后无法核实；禁止静默重调）。</summary>
    OutcomeUnknown,

    /// <summary>命中停止条件（如硬冲突、关卡触发）。</summary>
    StopCondition,

    /// <summary>预算耗尽。</summary>
    BudgetExhausted,

    /// <summary>作者请求暂停。</summary>
    UserRequest,

    /// <summary>计划步自报重大方向变更，等待作者放行或否决（见 <see cref="PendingDirectionGate"/>）。</summary>
    GateRequired,
}

/// <summary>批次预算（只缩不扩）。</summary>
/// <param name="MaxModelCalls">模型调用次数上限。</param>
/// <param name="MaxOutputTokensPerCall">单次调用输出 token 上限。</param>
/// <param name="MaxRepairRounds">每章最多修订轮次。</param>
public sealed record ProductionBudget(
    int MaxModelCalls,
    int? MaxOutputTokensPerCall = null,
    int MaxRepairRounds = 1)
{
    /// <summary>校验为正值。</summary>
    public ProductionBudget Validated()
    {
        if (MaxModelCalls < 1 || MaxRepairRounds < 0)
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest,
                "budget must have positive MaxModelCalls and non-negative MaxRepairRounds");
        }

        return this;
    }
}

/// <summary>累计消耗（单调不减）。</summary>
public sealed record BatchSpend(int ModelCalls)
{
    /// <summary>零消耗。</summary>
    public static BatchSpend Zero { get; } = new(0);

    /// <summary>累加一次调用。</summary>
    public BatchSpend AddCall() => new(ModelCalls + 1);
}

/// <summary>停止条件。</summary>
/// <param name="StopOnHardConflict">审校发现硬冲突时停止后续章节。</param>
/// <param name="StopOnGateRequired">触发方向关卡时停止。</param>
public sealed record ProductionStopConditions(
    bool StopOnHardConflict = true,
    bool StopOnGateRequired = true);

/// <summary>
/// 待处置的 outcome-unknown 外部调用（仅当批次真实处于该状态时非空）：
/// UI 据此只允许处理服务端给出的调用，不从文案解析、不让作者手抄内部键。
/// <see cref="INovelProductionService.ResolveUnknownOutcomeAsync"/> 必须核对传入
/// <c>memoKey</c> 等于当前批次记录的 <see cref="MemoKey"/>。
/// </summary>
/// <param name="MemoKey">待处置步骤的 memo 键（durable memo 命名空间内）。</param>
/// <param name="TaskId">产生该调用的 durable task id（核对实际执行世代）。</param>
/// <param name="StepDisplayName">人类可读步骤名（如「第 3 章 · 正文主笔」）仅供展示。</param>
/// <param name="RequestFingerprint">该次外部请求载荷的规范指纹（操作员核对 provider 侧记录用）。</param>
public sealed record PendingUnknownCall(
    string MemoKey,
    string TaskId,
    string StepDisplayName,
    string RequestFingerprint);

/// <summary>方向影响（计划步自报；与 <c>Longe.Novel.Review.DirectionImpact</c> 同语义）。</summary>
public enum PlanDirectionImpact
{
    /// <summary>无方向性影响（默认：计划未声明）。</summary>
    None,

    /// <summary>轻微方向调整（细节、节奏、局部冲突）。</summary>
    Minor,

    /// <summary>重大方向变更（主线走向、人物命运、世界观规则、结局）。</summary>
    Major,
}

/// <summary>方向关卡裁决。</summary>
public enum DirectionGateDecision
{
    /// <summary>放行该方向：本章可以继续下笔。</summary>
    Approve,

    /// <summary>否决该方向：本批停止（保留已成稿与成本账）。</summary>
    Reject,
}

/// <summary>
/// 待裁决的方向关卡：计划步自报重大方向影响、且批次停止条件要求关卡时非空。
/// UI 只能凭这份服务端给出的材料做放行/否决，不从文案解析。
/// </summary>
/// <param name="Chapter">触发关卡（尚未下笔）的章号。</param>
/// <param name="Impact">计划自报的方向影响等级。</param>
/// <param name="PlanMemoKey">该章计划步的 durable memo 键（关卡身份的一部分，不重跑计划）。</param>
/// <param name="PlanFingerprint">计划结果的规范指纹：放行必须与之匹配，计划换代即失效。</param>
/// <param name="Notes">计划自报的方向说明（供作者判断）。</param>
public sealed record PendingDirectionGate(
    int Chapter,
    PlanDirectionImpact Impact,
    string PlanMemoKey,
    string PlanFingerprint,
    IReadOnlyList<string> Notes);

/// <summary>
/// 有界章节批次（#1049 ProductionBatch）。执行态由 durable task record 承载；
/// 业务记录（批次/简报/进度）经 core 附属记录事务持久。
/// </summary>
/// <param name="BatchId">批次 id。</param>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="ApprovedPlanRevision">批准的计划文档修订。</param>
/// <param name="ContractRevision">批准的创作契约文档修订。</param>
/// <param name="ReadSet">启动时固定的读集。</param>
/// <param name="ChapterStart">起始章号。</param>
/// <param name="ChapterEnd">结束章号（含）。</param>
/// <param name="Budget">预算（只缩不扩）。</param>
/// <param name="StopConditions">停止条件。</param>
/// <param name="State">状态。</param>
/// <param name="TaskIds">关联 durable task id。</param>
/// <param name="Spend">累计消耗（单调不减）。</param>
/// <param name="HoldReason">暂停/阻塞原因。</param>
/// <param name="HoldDetail">原因细节文本。</param>
/// <param name="PendingUnknownCall">真实 outcome-unknown 时的待核对调用；其余情况为 null。</param>
/// <param name="SceneNodeId">本批场景结构节点 id（可空 = 按章号推导）。</param>
/// <param name="PovEntityId">本批默认视角角色实体 id（可空 = 作者全知/非人物视角）。</param>
/// <param name="ContextTokenBudget">单次上下文编译预算（估算 token）。</param>
/// <param name="PendingDirectionGate">真实待裁决的方向关卡；其余情况为 null。</param>
public sealed record ProductionBatch(
    string BatchId,
    string BookId,
    string BranchId,
    long ApprovedPlanRevision,
    long ContractRevision,
    IReadOnlyList<NovelDocumentRef> ReadSet,
    int ChapterStart,
    int ChapterEnd,
    ProductionBudget Budget,
    ProductionStopConditions StopConditions,
    ProductionBatchState State,
    IReadOnlyList<string> TaskIds,
    BatchSpend Spend,
    ProductionHoldReason? HoldReason = null,
    string? HoldDetail = null,
    PendingUnknownCall? PendingUnknownCall = null,
    string? SceneNodeId = null,
    string? PovEntityId = null,
    int ContextTokenBudget = 6000,
    NovelBaselineDependency? ApprovedBaselines = null,
    PendingDirectionGate? PendingDirectionGate = null);

/// <summary>职业任务规格（#1049 ProfessionTaskSpec）。</summary>
public sealed record ProfessionTaskSpec(
    string ProfessionId,
    string DisplayName,
    string RoleSummary,
    NovelContextPurpose InputPurpose,
    IReadOnlyList<string> AllowedActions,
    IReadOnlyList<string> WriteDocumentKinds,
    string OutputSchemaHint,
    IReadOnlyList<string> CheckerIds,
    int MaxCalls)
{
    /// <summary>是否允许指定动作。</summary>
    public bool Allows(string action) => AllowedActions.Contains(action);
}

/// <summary>内置职业目录（#1049 十一种职业；按任务短调用，不常驻）。</summary>
public static class NovelProfessions
{
    /// <summary>创作统筹。</summary>
    public const string Coordinator = "coordinator";

    /// <summary>剧情策划。</summary>
    public const string PlotArchitect = "plot-architect";

    /// <summary>角色编辑。</summary>
    public const string CharacterEditor = "character-editor";

    /// <summary>世界/道具/能力设定编辑。</summary>
    public const string WorldEditor = "world-editor";

    /// <summary>资料研究员。</summary>
    public const string Researcher = "researcher";

    /// <summary>正文主笔。</summary>
    public const string LeadWriter = "lead-writer";

    /// <summary>对白与文风精修。</summary>
    public const string StyleEditor = "style-editor";

    /// <summary>连续性编辑。</summary>
    public const string ContinuityEditor = "continuity-editor";

    /// <summary>审稿/试读。</summary>
    public const string Reviewer = "reviewer";

    /// <summary>视觉编辑（本批无媒体 provider：仅提示词准备）。</summary>
    public const string VisualEditor = "visual-editor";

    /// <summary>成稿/导出编辑。</summary>
    public const string ExportEditor = "export-editor";

    /// <summary>默认职业目录。</summary>
    public static readonly IReadOnlyList<ProfessionTaskSpec> DefaultCatalog =
    [
        new ProfessionTaskSpec(
            Coordinator, "创作统筹", "批次计划、简报与方向关卡判定",
            NovelContextPurpose.AuthorPlanning,
            ["plan", "brief", "gate-check"], [nameof(NovelDocumentKind.Outline)],
            "batch-plan-json", [ContinuityEditor], 6),
        new ProfessionTaskSpec(
            PlotArchitect, "剧情策划", "章纲、事件序列与伏笔布局",
            NovelContextPurpose.AuthorPlanning,
            ["plan"], [nameof(NovelDocumentKind.Outline)],
            "chapter-plan-json", [Reviewer], 4),
        new ProfessionTaskSpec(
            CharacterEditor, "角色编辑", "人物小传与动机一致性",
            NovelContextPurpose.AuthorPlanning,
            ["draft", "revise"], [nameof(NovelDocumentKind.Character)],
            "character-doc-markdown", [ContinuityEditor], 4),
        new ProfessionTaskSpec(
            WorldEditor, "世界/设定编辑", "世界规则、道具与能力体系",
            NovelContextPurpose.AuthorPlanning,
            ["draft", "revise"], [nameof(NovelDocumentKind.World), nameof(NovelDocumentKind.Item), nameof(NovelDocumentKind.Ability)],
            "setting-doc-markdown", [ContinuityEditor], 4),
        new ProfessionTaskSpec(
            Researcher, "资料研究员", "外部资料检索与引用（宿主权限内）",
            NovelContextPurpose.AuthorPlanning,
            ["research"], [],
            "research-notes-json", [Reviewer], 3),
        new ProfessionTaskSpec(
            LeadWriter, "正文主笔", "章节正文起草",
            NovelContextPurpose.DraftScene,
            ["draft"], [nameof(NovelDocumentKind.Manuscript)],
            "chapter-manuscript-markdown", [StyleEditor, Reviewer], 8),
        new ProfessionTaskSpec(
            StyleEditor, "对白与文风精修", "措辞、重复与文风统一（范围内自动修订）",
            NovelContextPurpose.Review,
            ["revise"], [nameof(NovelDocumentKind.Manuscript)],
            "style-patch-json", [Reviewer], 4),
        new ProfessionTaskSpec(
            ContinuityEditor, "连续性编辑", "跨章一致性与影响修复（经 N08/N09 接口）",
            NovelContextPurpose.Review,
            ["analyze", "revise"], [nameof(NovelDocumentKind.Manuscript), nameof(NovelDocumentKind.Character), nameof(NovelDocumentKind.World)],
            "continuity-report-json", [Reviewer], 4),
        new ProfessionTaskSpec(
            Reviewer, "审稿/试读", "独立审稿（检测只产 Finding 不写稿）",
            NovelContextPurpose.Review,
            ["review"], [],
            "review-findings-json", [], 4),
        new ProfessionTaskSpec(
            VisualEditor, "视觉编辑", "视觉简报准备（本批无媒体 provider，仅文案）",
            NovelContextPurpose.AuthorPlanning,
            ["prepare-brief"], [],
            "visual-brief-json", [], 2),
        new ProfessionTaskSpec(
            ExportEditor, "成稿/导出编辑", "章节排序、格式与导出清单",
            NovelContextPurpose.Review,
            ["export"], [],
            "export-manifest-json", [ContinuityEditor], 2),
    ];

    /// <summary>按 ID 查找职业；不存在返回 null。</summary>
    public static ProfessionTaskSpec? Find(string professionId)
        => DefaultCatalog.FirstOrDefault(item => item.ProfessionId == professionId);
}

/// <summary>章节简报（#1049 ChapterBrief）。</summary>
public sealed record ChapterBrief(
    string BatchId,
    int ChapterNumber,
    string ChapterDocumentId,
    long ChapterRevision,
    IReadOnlyList<string> PlotChanges,
    IReadOnlyList<string> CharacterChanges,
    IReadOnlyList<string> OpenDecisions,
    IReadOnlyList<string> FixedIssues,
    IReadOnlyList<string> OpenIssues,
    IReadOnlyList<string> CoverageGaps,
    string? NextChapterPlan,
    BatchSpend Spend);

/// <summary>批次提案输入（可为每批声明叙事边界：场景节点/视角/上下文预算）。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="ApprovedPlanRevision">已批准的计划文档修订。</param>
/// <param name="ContractRevision">已批准的创作契约文档修订。</param>
/// <param name="ReadSet">启动时固定的读集（提案基线的文档修订）。</param>
/// <param name="ChapterStart">起始章号。</param>
/// <param name="ChapterEnd">结束章号（含）。</param>
/// <param name="Budget">预算（只缩不扩）。</param>
/// <param name="StopConditions">停止条件。</param>
/// <param name="SceneNodeId">场景结构节点 id（可空）。</param>
/// <param name="PovEntityId">默认视角角色实体 id（可空 = 作者全知）。</param>
/// <param name="ContextTokenBudget">单次上下文编译预算。</param>
public sealed record BatchProposal(
    string BookId,
    string BranchId,
    long ApprovedPlanRevision,
    long ContractRevision,
    IReadOnlyList<NovelDocumentRef> ReadSet,
    int ChapterStart,
    int ChapterEnd,
    ProductionBudget Budget,
    ProductionStopConditions StopConditions,
    string? SceneNodeId = null,
    string? PovEntityId = null,
    int ContextTokenBudget = 6000,
    NovelBaselineDependency? ApprovedBaselines = null);
