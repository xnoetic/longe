using System.Security.Cryptography;
using System.Text;
using Longe.Novel.Core;

namespace Longe.Novel.Production.Local;

/// <summary>core 附属记录的 RecordKind 词汇（由本能力包声明；core 只管事务语义）。</summary>
public static class NovelRecordKinds
{
    /// <summary>生产批次提案记录。</summary>
    public const string Batch = "production.batch";

    /// <summary>批次状态迁移记录（append-only；当前状态=RecordId 序号最大者）。</summary>
    public const string BatchState = "production.batch-state";

    /// <summary>批次关联的 durable 任务记录（Start/Resume 各一条）。</summary>
    public const string BatchTask = "production.batch-task";

    /// <summary>批次操作幂等回执（approve/start/pause/resume/cancel/resolve 各一条）。</summary>
    public const string Operation = "production.operation";

    /// <summary>章节步骤进度记录（跨任务恢复的进度权威）。</summary>
    public const string Progress = "production.progress";

    /// <summary>章节简报记录。</summary>
    public const string ChapterBrief = "production.chapter-brief";

    /// <summary>outcome-unknown 人工裁决记录。</summary>
    public const string LlmResolution = "production.llm-resolution";

    /// <summary>外部调用 in-flight 意图记录（核心权威：崩溃/换任务后据此判 outcome-unknown，禁止静默重调）。</summary>
    public const string Inflight = "production.inflight";

    /// <summary>步骤提交标记（与文档修订同事务写入：崩溃后据此判定“已提交、未记进度”并原样恢复）。</summary>
    public const string CommitReceipt = "production.commit-receipt";

    /// <summary>计划步自报的方向影响（与计划正文同事务写入；关卡与简报都以它为权威）。</summary>
    public const string DirectionImpact = "production.direction-impact";

    /// <summary>方向关卡记录（pending / approved / rejected；记录本身是关卡的唯一权威）。</summary>
    public const string DirectionGate = "production.direction-gate";

    /// <summary>规划外部调用 in-flight 意图记录（崩溃后用于 outcome-unknown 判定）。</summary>
    public const string PlanningInflight = "production.planning-inflight";

    /// <summary>概念生成结果记录（幂等缓存 + 审计）。</summary>
    public const string ConceptResult = "production.concept-result";

    /// <summary>开书方向采纳记录。</summary>
    public const string DirectionDecision = "production.direction-decision";

    /// <summary>大纲变体状态记录。</summary>
    public const string VariantState = "outline.variant-state";

    /// <summary>大纲变体内容记录（BaseSnapshot 等不可变字段）。</summary>
    public const string VariantBody = "outline.variant";

    /// <summary>设定文档扩写结果（幂等重放用）。</summary>
    public const string ExpandResult = "production.expand-result";

    /// <summary>大纲变体选择回执（requestId 幂等 + 冲突重放）。</summary>
    public const string VariantSelection = "outline.variant-selection";

    /// <summary>本书“当前选中变体”的唯一权威记录（CAS 保证并发选向只有一个赢家）。</summary>
    public const string Selection = "outline.selection";
}

/// <summary>稳定的记录/请求 ID 构造。</summary>
public static class NovelIds
{
    /// <summary>批次状态记录 ID：单条 CAS 记录（状态迁移的唯一权威）。</summary>
    public static string BatchStateId(string batchId) => batchId;

    /// <summary>批次当前执行任务记录 ID（同一批次同时只有一个活跃任务）。</summary>
    public static string ActiveTaskId(string batchId) => $"{batchId}:active-task";

    /// <summary>一次恢复的 claim 记录 ID：世代键是这次暂停时 batch-state 记录的 exact revision（同一次暂停的并发恢复同键、只有一个赢家；不按上一次执行任务推断世代）。</summary>
    public static string ResumeClaimId(string batchId, string pausedStateRevision)
        => $"{batchId}:resume:{pausedStateRevision}";

    /// <summary>本书当前选中变体记录 ID。</summary>
    public static string SelectionId(string bookId) => $"{bookId}:selected";

    /// <summary>进度记录 ID。</summary>
    public static string ProgressId(string batchId, int chapter, string step)
        => $"{batchId}:ch{chapter:D4}:{step}";

    /// <summary>步骤提交标记记录 ID。</summary>
    public static string CommitMarkerId(string batchId, int chapter, string step)
        => $"{batchId}:committed:ch{chapter:D4}:{step}";

    /// <summary>memo 键（task Memos 命名空间内）。</summary>
    public static string Memo(string batchId, string stepKey) => $"{batchId}:{stepKey}";

    /// <summary>in-flight 意图记录 ID（batchId + memoKey）。</summary>
    public static string InflightId(string batchId, string memoKey) => $"{batchId}:{memoKey}";

    /// <summary>简报记录 ID。</summary>
    public static string BriefId(string batchId, int chapter) => $"{batchId}:ch{chapter:D4}";

    /// <summary>裁决记录 ID。</summary>
    public static string ResolutionId(string batchId, string memoKey) => $"{batchId}:res:{memoKey}";

    /// <summary>方向影响记录 ID（每批每章一条，与计划提交同事务）。</summary>
    public static string DirectionImpactId(string batchId, int chapter)
        => $"{batchId}:impact:ch{chapter:D4}";

    /// <summary>方向关卡记录 ID（每批每章一条；放行/否决以 CAS 改写它，不另立第二份权威）。</summary>
    public static string DirectionGateId(string batchId, int chapter)
        => $"{batchId}:gate:ch{chapter:D4}";

    /// <summary>章节正文文档 ID（稳定、不以标题作身份）。</summary>
    public static string ChapterDocumentId(int chapterNumber) => $"chapter-{chapterNumber:D4}";

    /// <summary>总纲文档 ID。</summary>
    public const string OutlineDocumentId = "volume-outline";

    /// <summary>主角小传文档 ID（N06 选向种子文档）。</summary>
    public const string ProtagonistDocumentId = "protagonist-sheet";

    /// <summary>世界规则文档 ID（N06 选向种子文档）。</summary>
    public const string WorldDocumentId = "world-sheet";

    /// <summary>试写章正文文档 ID（N06 选向产物，N07 试写目标）。</summary>
    public const string TrialChapterDocumentId = "chapter-0001";

    /// <summary>契约文档 ID。</summary>
    public const string ContractDocumentId = "creative-contract";
}

/// <summary>后台批次的合成 AI 操作者：绝不继承 Human 绕 ownership。
/// 使用 core 正式的 <see cref="NovelActorKind.Task"/>（<c>task:&lt;durableId&gt;</c>）身份：
/// 可写 AI 区，永远不能改作者块或替作者做断言决策；所有提交同时携带
/// SourceTaskId 指回 durable task。</summary>
public static class NovelTaskActor
{
    /// <summary>为某个 durable 任务派生操作者（<c>task:&lt;durableId&gt;</c>）。</summary>
    public static NovelActor ForTask(string taskId)
        => new(NovelActorKind.Task, $"task:{taskId}");

    /// <summary>来源任务 id（SourceTaskId 字段值）。</summary>
    public static string SourceTaskId(string taskId) => $"durable:{taskId}";

    /// <summary>从操作者推出 SourceTaskId（Task 身份才有；其余返回 null）。</summary>
    public static string? SourceTaskIdOf(NovelActor actor)
        => actor.Kind == NovelActorKind.Task &&
            actor.Id.StartsWith("task:", StringComparison.Ordinal) && actor.Id.Length > 5
                ? SourceTaskId(actor.Id[5..])
                : null;
}

/// <summary>规范哈希（十六进制小写）。</summary>
public static class NovelHash
{
    /// <summary>SHA-256 hex。</summary>
    public static string Sha256Hex(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(bytes);
    }

    /// <summary>对象的规范化 JSON 哈希。</summary>
    public static string CanonicalHash(object value)
        => Sha256Hex(System.Text.Json.JsonSerializer.Serialize(value));
}
