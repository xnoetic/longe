namespace Longe.Novel.Review;

using Longe.Novel.Core;
using Longe.Novel.Production;

/// <summary>发现种类（#1051：不以审美建议作硬一致性失败）。</summary>
public enum FindingKind
{
    /// <summary>可验证冲突（同作用域互斥事实）。</summary>
    VerifiableConflict,

    /// <summary>待确认（证据不足；「没检索到」不断言不存在）。</summary>
    NeedsConfirmation,

    /// <summary>审美/文风建议。</summary>
    StyleSuggestion,
}

/// <summary>严重度。</summary>
public enum FindingSeverity
{
    /// <summary>提示。</summary>
    Info,

    /// <summary>次要。</summary>
    Minor,

    /// <summary>重要。</summary>
    Major,

    /// <summary>致命（阻塞审定导出的高影响未处理项）。</summary>
    Critical,
}

/// <summary>发现状态。</summary>
public enum FindingStatus
{
    /// <summary>开放。</summary>
    Open,

    /// <summary>已确认待修。</summary>
    Acknowledged,

    /// <summary>已豁免（绑定证据指纹）。</summary>
    Waived,

    /// <summary>已解决（有验证证据）。</summary>
    Resolved,

    /// <summary>已驳回。</summary>
    Dismissed,
}

/// <summary>一条审校发现（#1051 Finding；检测阶段只产 Finding，禁止直接写稿）。</summary>
/// <remarks>
/// <para>
/// <b>证据分两类，绝不混用（#1118）</b>：<see cref="Evidence"/> 只放被审正文（本次扫描集合）
/// 的引用，它是修订提案/修复目标/改动集影响项/覆盖统计的唯一来源；
/// <see cref="BaselineEvidence"/> 放报告钉住的作者基线（创作契约 / 正史）在**钉住修订**下的引用，
/// 只是判决依据的“参照”，永远不是可改正文。审校拿契约当意图基线，就必须能用契约条款作证据，
/// 但契约块不能因此出现在任何写路径上。
/// </para>
/// <para>
/// 旧记录没有 <see cref="BaselineEvidence"/> 字段，反序列化为 <see langword="null"/>；
/// 读者用 <see cref="EffectiveBaselineEvidence"/> 取值，不会把缺失当成“证据不存在”以外的含义。
/// </para>
/// </remarks>
/// <param name="Id">发现 id（报告内唯一）。</param>
/// <param name="ReportId">所属报告 id。</param>
/// <param name="Kind">发现种类。</param>
/// <param name="Severity">严重度。</param>
/// <param name="Evidence">被审正文证据（非空：发现必须锚定在被审正文）。</param>
/// <param name="Explanation">模型/规则给出的解释。</param>
/// <param name="MissingEvidence">已知缺口证据。</param>
/// <param name="Status">处理状态。</param>
/// <param name="BaselineEvidence">作者基线（契约/正史）在钉住修订下的引用（只作参照，不是可改正文）。</param>
public sealed record Finding(
    string Id,
    string ReportId,
    FindingKind Kind,
    FindingSeverity Severity,
    IReadOnlyList<NovelSourceRef> Evidence,
    string Explanation,
    IReadOnlyList<NovelSourceRef> MissingEvidence,
    FindingStatus Status = FindingStatus.Open,
    IReadOnlyList<NovelSourceRef>? BaselineEvidence = null)
{
    /// <summary>作者基线证据（缺省空；旧记录可读）。</summary>
    public IReadOnlyList<NovelSourceRef> EffectiveBaselineEvidence => BaselineEvidence ?? [];
}

/// <summary>
/// 一条**未被采纳**的发现（#1118）：证据无法定位时必须留下可读原因，而不是只在
/// <see cref="ReviewReport.UnknownAreas"/> 里留一个代码——否则作者分不清“真没查到”和“证据格式被拒”。
/// </summary>
/// <param name="Ordinal">模型输出里的序号（1 起；用于回指原始应答）。</param>
/// <param name="DocumentId">模型声明的目标文档（可能为空/未知文档）。</param>
/// <param name="Kind">模型声明的发现种类原文。</param>
/// <param name="Explanation">模型原解释的截断摘要（不是全文，避免把不受信内容整段搬进报告）。</param>
/// <param name="Reason">拒绝原因码（稳定短码，如 <c>invalid-evidence:baseline-only:creative-contract</c>）。</param>
public sealed record RejectedFinding(
    int Ordinal,
    string? DocumentId,
    string? Kind,
    string Explanation,
    string Reason);

/// <summary>审校检查类别词汇（请求与实际覆盖都用同一组稳定短码）。</summary>
public static class ReviewCheckKinds
{
    /// <summary>引用/状态/格式等确定性规则检查。</summary>
    public const string Rules = "rules";

    /// <summary>语义一致性（人物知情/关系/世界约束/因果）。</summary>
    public const string Semantic = "semantic";

    /// <summary>重复与文风（审美建议，不作为硬一致性失败）。</summary>
    public const string Style = "style";

    /// <summary>占位/空章/未完成项。</summary>
    public const string Placeholder = "placeholder";

    /// <summary>默认检查集合（规则 + 语义 + 占位）。</summary>
    public static readonly IReadOnlyList<string> Default = [Rules, Semantic, Placeholder];
}

/// <summary>审校请求（#1051 ReviewRequest）。</summary>
public sealed record ReviewRequest(
    NovelSnapshot Snapshot,
    IReadOnlyList<string> ScopeDocumentIds,
    IReadOnlyList<string> ContextPackIds,
    IReadOnlyList<string> CheckKinds,
    int MaxModelCalls);

/// <summary>审校报告（#1051 ReviewReport：读集、扫描范围、覆盖、unknown 与版本）。</summary>
/// <remarks>
/// <para>
/// <b>冻结字段（Export/工具可依赖）</b>：<see cref="CheckedKinds"/> 是**实际完成**的检查种类
/// （<see cref="ReviewCheckKinds"/> 词汇），不是请求里声明的种类；<see cref="ReadSet"/> 是本次审校
/// 实际依赖的文档修订（含正文与作者基线）；<see cref="Baselines"/> 是基线指针依赖（Canon/Intent，
/// 含完整 doc + rev），指针改指后该报告即失效；<see cref="UnscannedDocumentIds"/> /
/// <see cref="UnknownAreas"/> 给出明确缺口。
/// </para>
/// <para>
/// <b>“成书有效”的判定</b>：报告必须覆盖目标文档（在 <see cref="ScannedDocumentIds"/> 中且不在
/// <see cref="UnscannedDocumentIds"/> 中）、没有 <see cref="UnknownAreas"/>、其 <see cref="ReadSet"/>
/// 里每个文档修订都等于当前快照修订、且 <see cref="Baselines"/> 与当前分支基线指针一致；
/// 只比“某章 revision 一致”**不足以**证明报告对冻结的整份快照仍然有效。
/// </para>
/// </remarks>
/// <param name="ReportId">报告 id。</param>
/// <param name="InputSnapshot">固定输入快照。</param>
/// <param name="ScannedDocumentIds">实际扫描的文档。</param>
/// <param name="UnscannedDocumentIds">未扫描的文档（缺口）。</param>
/// <param name="ReadSet">实际依赖的文档修订（正文 + 作者基线）。</param>
/// <param name="Findings">发现。</param>
/// <param name="Coverage">人类可读覆盖摘要。</param>
/// <param name="UnknownAreas">未覆盖/未知区域。</param>
/// <param name="RuleVersion">规则版本。</param>
/// <param name="ModelVersion">模型版本（未调用时为空）。</param>
/// <param name="ModelCalls">实际模型调用次数。</param>
/// <param name="CheckedKinds">**实际完成**的检查种类（不是请求种类）。</param>
/// <param name="Baselines">基线指针依赖（Canon/Intent，含完整 doc + rev）。</param>
/// <param name="RejectedFindings">证据无法定位而未采纳的发现（含原因码；缺省空，旧记录可读）。</param>
public sealed record ReviewReport(
    string ReportId,
    NovelSnapshot InputSnapshot,
    IReadOnlyList<string> ScannedDocumentIds,
    IReadOnlyList<string> UnscannedDocumentIds,
    IReadOnlyList<NovelDocumentRef> ReadSet,
    IReadOnlyList<Finding> Findings,
    string Coverage,
    IReadOnlyList<string> UnknownAreas,
    string RuleVersion,
    string? ModelVersion,
    int ModelCalls = 0,
    IReadOnlyList<string>? CheckedKinds = null,
    NovelBaselineDependency? Baselines = null,
    IReadOnlyList<RejectedFinding>? RejectedFindings = null)
{
    /// <summary>覆盖是否完整（未扫区/unknown 均非空即不完整）。</summary>
    public bool CoverageComplete => UnscannedDocumentIds.Count == 0 && UnknownAreas.Count == 0;

    /// <summary>未采纳的发现（缺省空；旧记录可读）。</summary>
    public IReadOnlyList<RejectedFinding> EffectiveRejectedFindings => RejectedFindings ?? [];

    /// <summary>实际完成的检查种类（缺省空 = 只做了确定性别名检查，调用方不得视为已审）。</summary>
    public IReadOnlyList<string> EffectiveCheckedKinds => CheckedKinds ?? [];

    /// <summary>
    /// 该报告对“这份当前快照 + 当前基线指针”是否仍然有效（Export/成书门禁用）。
    /// </summary>
    /// <param name="currentSnapshot">当前分支快照。</param>
    /// <param name="canon">当前 Canon 指针。</param>
    /// <param name="intent">当前 Intent 指针。</param>
    public bool IsCurrentFor(
        NovelSnapshot currentSnapshot, NovelDocumentRef? canon, NovelDocumentRef? intent)
        => CoverageComplete
            // 精确作品/分支：同名文档同修订的另一本书/分支不算“当前”。
            && string.Equals(InputSnapshot.BookId, currentSnapshot.BookId, StringComparison.Ordinal)
            && string.Equals(InputSnapshot.BranchId, currentSnapshot.BranchId, StringComparison.Ordinal)
            // ReadSet 只放“当前 head 级”依赖（基线钉旧修订的文档不在这里，否则会永远 stale）。
            && ReadSet.All(reference =>
                currentSnapshot.DocumentRevisions.GetValueOrDefault(reference.DocumentId) == reference.Revision)
            && (Baselines?.Canon ?? null) == canon
            && (Baselines?.Intent ?? null) == intent;
}

/// <summary>修订提案的方向影响评级。</summary>
public enum DirectionImpact
{
    /// <summary>无（普通措辞/重复/计划内一致性修补）。</summary>
    None,

    /// <summary>次要。</summary>
    Minor,

    /// <summary>核心身份/命运/关系逆转、世界规则边界、主线或契约冲突：停方向关卡。</summary>
    Major,
}

/// <summary>修订提案（#1051 RevisionProposal；检测与修稿分离）。</summary>
/// <param name="ProposalId">提案 id。</param>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="ChangeSetId">所属改动集（修稿授权来自该改动集的可信记录）。</param>
/// <param name="BaseSnapshot">提案基底快照。</param>
/// <param name="ReadSet">读依赖。</param>
/// <param name="ApprovedWriteScope">
/// **由可信授权推导**的写范围（不是调用方自报）：应用时原样交给 core 校验。
/// </param>
/// <param name="Changes">补丁。</param>
/// <param name="FindingIds">关联发现。</param>
/// <param name="DirectionImpact">方向影响（有效值取自报与 Finding 推导的较大者）。</param>
/// <param name="EstimatedModelCalls">预估模型调用次数。</param>
public sealed record RevisionPatchProposal(
    string ProposalId,
    string BookId,
    string BranchId,
    string ChangeSetId,
    NovelSnapshot BaseSnapshot,
    NovelReadSet ReadSet,
    NovelWriteScope ApprovedWriteScope,
    IReadOnlyList<NovelChange> Changes,
    IReadOnlyList<string> FindingIds,
    DirectionImpact DirectionImpact,
    int EstimatedModelCalls);

/// <summary>提案应用结果。</summary>
public abstract record ProposalApplyOutcome
{
    private ProposalApplyOutcome()
    {
    }

    /// <summary>已提交（同 requestId 重放返回原结果，不双写）。</summary>
    public sealed record Committed(string RequestId, NovelCommitReceipt Receipt) : ProposalApplyOutcome;

    /// <summary>同块/同文档被并发编辑：CAS 冲突（保留草案，不覆盖新稿）。</summary>
    public sealed record Conflict(
        string Code,
        string Message,
        IReadOnlyDictionary<string, long> CurrentRevisions) : ProposalApplyOutcome;

    /// <summary>补丁越出批准范围。</summary>
    public sealed record ScopeDenied(string Reason) : ProposalApplyOutcome;

    /// <summary>方向关卡：Major 级改动需要作者显式拍板。</summary>
    public sealed record GateRequired(string Reason) : ProposalApplyOutcome;
}

/// <summary>
/// 提案草稿输入（修稿职业产出补丁后提交服务校验）。
/// </summary>
/// <remarks>
/// <b>没有“自报授权”字段</b>：写范围只能来自改动集上由人类签发的
/// <see cref="NovelRepairAuthorization"/>（<see cref="IContinuityService.ApproveRepairScopeAsync"/>）。
/// 模型/Agent 即使把文档列表写得很宽，也会在服务侧被文档/块范围与“旧章授权”两道关卡拦下。
/// </remarks>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="ChangeSetId">目标改动集（授权来源）。</param>
/// <param name="BaseSnapshot">提案基底快照。</param>
/// <param name="ReadSet">读依赖。</param>
/// <param name="DocumentIds">草案声称要改的文档（必须被授权覆盖）。</param>
/// <param name="Changes">补丁。</param>
/// <param name="FindingIds">关联发现（可为空；不因此扩大权限）。</param>
/// <param name="DirectionImpact">自报方向影响（服务取更大者）。</param>
public sealed record ProposalDraft(
    string BookId,
    string BranchId,
    string ChangeSetId,
    NovelSnapshot BaseSnapshot,
    NovelReadSet ReadSet,
    IReadOnlyList<string> DocumentIds,
    IReadOnlyList<NovelChange> Changes,
    IReadOnlyList<string> FindingIds,
    DirectionImpact DirectionImpact);

/// <summary>证据豁免（#1051 Waiver：证据变化失效，不永久屏蔽）。</summary>
public sealed record EvidenceWaiver(
    string FindingId,
    string Reason,
    string Scope,
    string EvidenceFingerprint,
    bool AuthorDecision,
    DateTimeOffset DecidedAt);

/// <summary>证据审校服务（#1051 INovelReviewService；所有操作带 NovelCaller）。</summary>
public interface INovelReviewService
{
    /// <summary>模型可用性。</summary>
    NovelModelStatus ModelStatus { get; }

    /// <summary>
    /// 执行审校（requestId 幂等）：规则检查确定性执行；语义检查经模型
    /// （缺席→该范围 Uncovered/NeedsConfirmation，不冒充全查）。产出只含 Finding。
    /// </summary>
    ValueTask<ReviewReport> ReviewAsync(
        string requestId, NovelCaller caller, ReviewRequest request,
        CancellationToken cancellation = default);

    /// <summary>读取历史报告。</summary>
    ValueTask<ReviewReport> GetReportAsync(
        NovelCaller caller, string bookId, string branchId, string reportId,
        CancellationToken cancellation = default);
}

/// <summary>受控修订服务（#1051 IRevisionProposalService；提交仍走 core）。</summary>
public interface IRevisionProposalService
{
    /// <summary>登记一条修订提案（校验补丁在批准范围内、引用的 Finding 存在）。</summary>
    ValueTask<RevisionPatchProposal> DraftAsync(
        string requestId, NovelCaller caller, ProposalDraft draft, CancellationToken cancellation = default);

    /// <summary>
    /// 应用提案：Major 方向影响且未获作者关卡授权时返回
    /// <see cref="ProposalApplyOutcome.GateRequired"/>；否则经 core CAS 提交
    /// （同块用户编辑→Conflict；requestId 重放返回原结果，不双写）。
    /// </summary>
    ValueTask<ProposalApplyOutcome> ApplyAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string proposalId,
        bool majorDirectionAuthorized = false, CancellationToken cancellation = default);
}
