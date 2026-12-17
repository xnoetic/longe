namespace Longe.Novel.Review;

using Longe.Novel.Core;
using Longe.Novel.Production;

/// <summary>review 域的 core 附属记录 RecordKind 词汇（Export/工具清点共用）。</summary>
public static class NovelReviewRecordKinds
{
    /// <summary>ChangeSet 聚合账。</summary>
    public const string ChangeSet = "continuity.changeset";

    /// <summary>影响账项。</summary>
    public const string ImpactItem = "continuity.impact-item";

    /// <summary>验证记录。</summary>
    public const string Verification = "continuity.verification";

    /// <summary>豁免记录。</summary>
    public const string Waiver = "continuity.waiver";

    /// <summary>审校报告。</summary>
    public const string Report = "review.report";

    /// <summary>修订提案。</summary>
    public const string Proposal = "review.proposal";

    /// <summary>提案应用结果（requestId 幂等回执）。</summary>
    public const string ProposalApply = "review.proposal-apply";

    /// <summary>影响分析的 inflight/结果 claim（nonce + payload 绑定，防重复付费调用）。</summary>
    public const string AnalysisClaim = "continuity.analysis-claim";

    /// <summary>自动聚合的消费水位（按分支持久化，重启可补未消费事件）。</summary>
    public const string Watermark = "continuity.watermark";

    /// <summary>审校的 inflight/结果 claim（nonce + 载荷指纹，防重复付费调用）。</summary>
    public const string ReviewClaim = "review.claim";

    /// <summary>提案应用的**请求身份 claim**（同 requestId 只承认一份输入身份）。</summary>
    public const string ProposalApplyClaim = "review.proposal-apply-claim";

    /// <summary>提案应用的冻结意图（完整提交载荷 + 授权版本 fence）。</summary>
    public const string ProposalApplyIntent = "review.proposal-apply-intent";

    /// <summary>修稿范围批准的 requestId 回执意图（规范载荷指纹 + 结果快照）。</summary>
    public const string RepairApprovalIntent = "continuity.approval-intent";

    /// <summary>作者取代的 requestId 回执意图（规范载荷指纹；同 requestId 换载荷即冲突）。</summary>
    public const string SupersedeIntent = "continuity.supersede-intent";

    /// <summary>按审校报告清账的 requestId 回执意图（规范载荷指纹 + 结果账项快照）。</summary>
    public const string VerificationIntent = "continuity.verification-intent";
}

/// <summary>ChangeSet 状态。</summary>
public enum ChangeSetStatus
{
    /// <summary>开放（存在未清账项）。</summary>
    Open,

    /// <summary>被新意图取代（历史保留）。</summary>
    Superseded,

    /// <summary>关闭（全部账项达到终态且无欠账）。</summary>
    Closed,
}

/// <summary>影响依赖种类（#1050：Exact 与 SemanticCandidate 呈现不同确信程度）。</summary>
public enum DependencyKind
{
    /// <summary>精确依赖（引用 SourceRef 直接命中）。</summary>
    Exact,

    /// <summary>语义候选（检索/模型推断，不声称穷尽）。</summary>
    SemanticCandidate,
}

/// <summary>影响账项状态（#1050）。</summary>
public enum ImpactState
{
    /// <summary>未扫描。</summary>
    Unscanned,

    /// <summary>需要编辑。</summary>
    NeedsEdit,

    /// <summary>补丁就绪（待应用）。</summary>
    PatchReady,

    /// <summary>待验证（补丁已应用或豁免后需复核）。</summary>
    NeedsVerification,

    /// <summary>已同步：必须引用匹配当前证据/目标 revision 的验证记录。</summary>
    Synchronized,

    /// <summary>
    /// 冲突：两个未清改动集改了**同一来源文档**，且两者之间没有作者取代关系（例如 Agent 改了作者仍有未清意图的来源）。
    /// 引用该来源的未清账项标为 Conflict：不能出修稿计划、不能被验证清账、照常挡审定导出；
    /// 只能由作者选定以哪个改动集为准（取代）或豁免解决。结果与两次分析的应用顺序无关。
    /// </summary>
    Conflict,

    /// <summary>延期（待办，不是通过）。</summary>
    Deferred,

    /// <summary>豁免（作者例外，绑定证据指纹；不等于验证通过）。</summary>
    Waived,

    /// <summary>未覆盖（扫描失败/未知范围）。</summary>
    Uncovered,
}

/// <summary>
/// 作者批准的修稿授权范围（#1051 步骤 3：旧稿修订需创作授权明确覆盖旧章）。
/// </summary>
/// <remarks>
/// 这是**可信持久授权**：只有人类作者能签发（<see cref="ApprovedBy"/> 以 <c>human:</c> 开头），
/// Agent/Task 的草案必须落在它的文档/块范围内；模型自报的 write scope 一律不作为授权依据。
/// </remarks>
/// <param name="ChangeSetId">授权所属改动集。</param>
/// <param name="DocumentIds">允许修改的文档。</param>
/// <param name="BlockIds">可选块级白名单（null = 该文档整篇放行）。</param>
/// <param name="AllowsPriorChapters">是否允许修改“旧章”（目标文档当前修订已前进过）。</param>
/// <param name="ApprovedBy">签发主体（必须 human:）。</param>
/// <param name="ApprovedAt">签发时间。</param>
public sealed record NovelRepairAuthorization(
    string ChangeSetId,
    IReadOnlyList<string> DocumentIds,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? BlockIds = null,
    bool AllowsPriorChapters = false,
    string? ApprovedBy = null,
    DateTimeOffset? ApprovedAt = null)
{
    /// <summary>文档是否在授权范围内。</summary>
    /// <param name="documentId">文档 id。</param>
    public bool CoversDocument(string documentId)
        => DocumentIds.Contains(documentId, StringComparer.Ordinal);

    /// <summary>块是否在授权范围内（未配置块白名单表示整篇放行）。</summary>
    /// <param name="documentId">文档 id。</param>
    /// <param name="blockId">块 id。</param>
    public bool CoversBlock(string documentId, string blockId)
        => BlockIds is null
            || !BlockIds.TryGetValue(documentId, out var blocks)
            || blocks.Contains(blockId, StringComparer.Ordinal);
}

/// <summary>
/// 修稿范围批准请求（**冻结**；作者批准某改动集可修哪些文档/块）。
/// </summary>
/// <remarks>
/// 只有人类作者能签发（服务侧 <c>RequireHuman</c>）；模型/Agent 只能读取批准结果，不能调用批准。
/// <see cref="ExpectedRevision"/> 是改动集记录的 CAS（**必填**）：作者表单加载时的修订必须原样带回，
/// 期间被别的批准/关闭改动过就返回 `novel/stale-revision`；缺失按 `novel/invalid-request` 拒绝——
/// 授权覆盖属于敏感写，不允许“不检查就覆盖”。
/// </remarks>
/// <param name="ChangeSetId">目标改动集。</param>
/// <param name="DocumentIds">允许修改的文档（必须非空，且都存在于当前分支）。</param>
/// <param name="BlockIds">可选块级白名单（documentId → 允许的块；null = 该文档整篇放行）。</param>
/// <param name="AllowsPriorChapters">是否允许修“旧章”（目标文档当前修订已前进过）。</param>
/// <param name="ExpectedRevision">改动集记录当前修订（**必填 CAS**；缺失即 `novel/invalid-request`）。</param>
/// <param name="Reason">批准理由（审计用）。</param>
public sealed record NovelRepairScopeApproval(
    string ChangeSetId,
    IReadOnlyList<string> DocumentIds,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? BlockIds = null,
    bool AllowsPriorChapters = false,
    long ExpectedRevision = 0,
    string? Reason = null);

/// <summary>一次作者改动的聚合账（#1050 ChangeSet；存储归 core 附属记录）。</summary>
/// <param name="Id">改动集 id。</param>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="BeforeSnapshotRevision">建账时的分支快照修订。</param>
/// <param name="TargetIntentRevision">建账时的作者意图基线修订。</param>
/// <param name="ChangedSources">本次改动的来源引用。</param>
/// <param name="UserIntent">意图说明。</param>
/// <param name="AuthorizedRepairScope">作者签发的修稿授权范围（只由批准入口写入）。</param>
/// <param name="Supersedes">作者显式声明被本意图取代的旧改动集 id（请求里声明的原值）。</param>
/// <param name="Status">账状态。</param>
/// <param name="SupersededBy">取代本改动集的新意图（作者取代关系的**被取代**端；历史保留）。</param>
/// <param name="SupersededChangeSetIds">被本改动集取代的旧意图（作者取代关系的**取代**端）。</param>
/// <param name="ConflictingChangeSetIds">读取时投影的同源冲突对端（无作者取代关系却改了同一来源文档）；不落盘。</param>
public sealed record ChangeSet(
    string Id,
    string BookId,
    string BranchId,
    long BeforeSnapshotRevision,
    long TargetIntentRevision,
    IReadOnlyList<NovelSourceRef> ChangedSources,
    string UserIntent,
    NovelRepairAuthorization? AuthorizedRepairScope,
    string? Supersedes,
    ChangeSetStatus Status,
    string? SupersededBy = null,
    IReadOnlyList<string>? SupersededChangeSetIds = null,
    IReadOnlyList<string>? ConflictingChangeSetIds = null);

/// <summary>一条影响账项（#1050 ImpactItem）。</summary>
public sealed record ImpactItem(
    string Id,
    string ChangeSetId,
    string TargetDocumentId,
    IReadOnlyList<NovelSourceRef> EvidenceSources,
    DependencyKind DependencyKind,
    long BaselineRevision,
    ImpactState State,
    string Reason,
    string? RepairProposalId = null,
    string? VerificationId = null);

/// <summary>
/// 验证记录：Synchronized 的唯一凭据。
/// </summary>
/// <remarks>
/// <see cref="Passed"/> 只是调用方的声明，不构成清账依据：绑定 <see cref="ReviewReportId"/>
/// 后，服务会核对真实保存的审校报告（覆盖该文档、同一固定快照、无未解决高影响发现）、
/// 目标文档当前修订与 <see cref="EvidenceRevisions"/>（必须非空且与当前快照一致）。
/// 任一项不满足时账项保持未解决，绝不因“自称成功”转 Synchronized。
/// </remarks>
/// <param name="Id">验证记录 id。</param>
/// <param name="ImpactItemId">目标账项 id。</param>
/// <param name="TargetDocumentId">目标文档 id。</param>
/// <param name="TargetRevisionVerified">被验证的目标文档修订（必须是修复后的新修订）。</param>
/// <param name="EvidenceRevisions">实际检查过的证据文档修订（不得为空）。</param>
/// <param name="Passed">调用方声明是否通过（需服务核对后才能清账）。</param>
/// <param name="Detail">说明。</param>
/// <param name="ReviewReportId">绑定的真实审校报告 id（缺省时视为证据不足，不清账）。</param>
public sealed record VerificationRecord(
    string Id,
    string ImpactItemId,
    string TargetDocumentId,
    long TargetRevisionVerified,
    IReadOnlyList<NovelDocumentRef> EvidenceRevisions,
    bool Passed,
    string? Detail = null,
    string? ReviewReportId = null);

/// <summary>影响分析请求：以一次 core 提交事务为单位（不按按键聚合）。</summary>
/// <remarks>
/// <b>不携带修稿授权</b>：`AuthorizedRepairScope` 只能由人类经
/// <see cref="IContinuityService.ApproveRepairScopeAsync"/> 签发；影响分析（含模型/Agent 路径）
/// 即使把 ApprovedBy 写成 <c>human:</c> 也绝不能写进账本，否则等于伪造作者批准。
/// </remarks>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="TransactionId">产生这笔改动的 core 事务 id（账的身份）。</param>
/// <param name="Changes">该事务的文档变化。</param>
/// <param name="UserIntent">作者/调用方对这次改动的意图说明。</param>
/// <param name="Supersedes">被本次意图取代的旧改动集 id。
/// <b>只有作者</b>能声明：<c>caller</c> 不是人类时带该字段一律 <c>novel/forbidden</c> 且不落任何记录
/// （否则 Agent 可以借取代把旧账移出未清清单，绕过验证）。</param>
public sealed record ImpactAnalysisRequest(
    string BookId,
    string BranchId,
    string TransactionId,
    IReadOnlyList<NovelChangedDocument> Changes,
    string UserIntent,
    string? Supersedes = null);

/// <summary>修稿计划（N09 未装时也独立可验收：只分析/计划）。</summary>
public sealed record RepairPlan(
    string ChangeSetId,
    IReadOnlyList<ImpactItem> PatchReadyItems,
    IReadOnlyList<ImpactItem> NeedsEditItems,
    IReadOnlyList<ImpactItem> UncoveredItems,
    bool SemanticCoverageComplete,
    NovelModelStatus Model);

/// <summary>
/// 连续性服务（#1050 IContinuityService；实现见 Longe.Novel.Review.Local）。
/// 每个操作显式携带可信 <see cref="NovelCaller"/>；账本读写全部经 core
/// 附属记录事务；本服务不维护第二份事实副本。
/// </summary>
public interface IContinuityService
{
    /// <summary>模型可用性（语义候选扫描用；缺席时只产 Exact+Uncovered，仍可验收）。</summary>
    NovelModelStatus ModelStatus { get; }

    /// <summary>
    /// 聚合一次编辑事务为 ChangeSet 并扫描影响（requestId 幂等）。
    /// Exact 依赖确定性登记；语义候选经模型扫描（缺席→Uncovered，不冒充穷尽）。
    /// 证据变化的旧 Synchronized/Waived 账项失效待复核。
    /// </summary>
    ValueTask<ChangeSet> AnalyzeImpactAsync(
        string requestId, NovelCaller caller, ImpactAnalysisRequest request,
        CancellationToken cancellation = default);

    /// <summary>读取一个 ChangeSet 的全部账项。</summary>
    ValueTask<IReadOnlyList<ImpactItem>> GetItemsAsync(
        NovelCaller caller, string bookId, string branchId, string changeSetId,
        CancellationToken cancellation = default);

    /// <summary>列出未关闭的改动集（总编简报/导出清点用）。</summary>
    ValueTask<IReadOnlyList<ChangeSet>> GetOutstandingAsync(
        NovelCaller caller, string bookId, string branchId, CancellationToken cancellation = default);

    /// <summary>
    /// 为改动集里待修的账项生成修稿计划。只有 <see cref="ImpactItem.RepairProposalId"/> 指向已登记修订提案
    /// （<see cref="IRevisionProposalService"/>，工具 <c>novel_propose_revision</c>）的账项，才会按读到时的修订
    /// CAS 提升为 <see cref="ImpactState.PatchReady"/>；其余账项在计划里保持 NeedsEdit 或 Uncovered，
    /// 且不带提案引用。计划本身不改正文，也不生成提案。
    /// </summary>
    ValueTask<RepairPlan> PlanRepairAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string changeSetId,
        CancellationToken cancellation = default);

    /// <summary>
    /// 登记验证记录：仅当 <c>Passed</c>、目标修订等于**当前快照**里该文档的修订、
    /// 证据修订与当前快照一致、且绑定的审校报告真的读过每条证据来源时，
    /// 账项才转 <see cref="ImpactState.Synchronized"/>；过时验证不清账。
    /// </summary>
    /// <remarks>
    /// 清账成功后账项的 <see cref="ImpactItem.BaselineRevision"/> 推进到被验证的修订（“账本按 revision
    /// 清项”）；此后目标文档或任一证据文档再变化，读路径即把账项降级为
    /// <see cref="ImpactState.NeedsVerification"/>，旧“通过”不能复用。
    /// 需要由持久化报告派生验证记录时用 <see cref="VerifyFromReviewAsync"/>。
    /// </remarks>
    ValueTask<ImpactItem> RecordVerificationAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        VerificationRecord record, CancellationToken cancellation = default);

    /// <summary>
    /// **按持久化审校报告清账**：验证记录的目标修订、证据集合与是否通过全部由“账项 + 该报告”推导，
    /// 调用方只给 <paramref name="impactItemId"/> 与 <paramref name="reviewReportId"/>，
    /// 自报的 <c>passed</c>/目标修订/证据一律不采信。
    /// </summary>
    /// <remarks>
    /// 这是把 <see cref="RecordVerificationAsync"/> 变成**可到达**动作的入口（HTTP 路由 <c>impact-verify</c>
    /// 与 Agent 工具 <c>novel_record_verification</c> 都走它）：报告不存在、报告未读账项的证据来源、
    /// 报告快照与当前修订不符时账项转 <see cref="ImpactState.NeedsVerification"/>，
    /// <see cref="ImpactItem.Reason"/> 记 <c>verification-rejected:&lt;原因&gt;</c> 而不是清账。
    /// 自报的 <c>passed</c>/目标修订/证据不是“忽略而是拒绝”：HTTP 路由按未映射成员返回 400，
    /// 工具参数表里也没有这些字段。同 <paramref name="requestId"/> 同载荷重放返回同一账项；
    /// 换载荷 <c>novel/request-conflict</c>。豁免仍是 Human 专属（本入口不能替代作者例外）。
    /// </remarks>
    /// <param name="requestId">幂等键。</param>
    /// <param name="caller">调用者（Human 与 Agent 都可以清账，但都不能自报通过）。</param>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="impactItemId">要清的影响账项。</param>
    /// <param name="reviewReportId">已持久化的审校报告 id（<see cref="INovelReviewService"/> 产出的报告）。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<ImpactItem> VerifyFromReviewAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        string impactItemId, string reviewReportId, CancellationToken cancellation = default);

    /// <summary>延期（待办；不是通过）。</summary>
    ValueTask<ImpactItem> DeferAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string impactItemId,
        string reason, CancellationToken cancellation = default);

    /// <summary>
    /// **冻结**：作者批准修稿范围（仅限 Human）。把可信的文档/块范围写进改动集，
    /// Agent/Task 的草案必须落在该范围内；带改动集记录 CAS 与 requestId 幂等。
    /// 同 requestId 同载荷重放返回同一改动集；换载荷 `novel/request-conflict`。
    /// </summary>
    /// <param name="requestId">幂等键。</param>
    /// <param name="caller">调用者（必须 Human）。</param>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="approval">批准范围。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<ChangeSet> ApproveRepairScopeAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        NovelRepairScopeApproval approval, CancellationToken cancellation = default);

    /// <summary>
    /// 豁免（仅限 Human；作者例外；绑定证据指纹）。
    /// </summary>
    /// <remarks>
    /// 豁免把账项钉在**作者看到的目标修订**上：<paramref name="expectedTargetRevision"/>
    /// 必须是当前快照里目标文档的修订，一致才写豁免并把 <see cref="ImpactItem.BaselineRevision"/>
    /// 推进到该修订，因此对一条“修稿已经推进过目标”的账项豁免后仍然算生效、改动集可以关闭。
    /// 不一致（读到账项之后目标又被改过）→ <c>novel/stale-revision</c>（409），**不写豁免记录、不改账项**：
    /// 账项的 CAS 只护账项本身，护不住文档修订，不能顺手把作者没看过的改动也一起豁免。
    /// 目标文档以后再变化，读路径即把账项降级为 <see cref="ImpactState.NeedsVerification"/>
    /// ——豁免不是永久屏蔽。证据来源变化（重扫写入新证据）同样靠指纹失效。
    /// </remarks>
    /// <param name="requestId">幂等键。</param>
    /// <param name="caller">调用者（必须 Human）。</param>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="impactItemId">要豁免的影响账项。</param>
    /// <param name="reason">作者理由（审计用）。</param>
    /// <param name="expectedTargetRevision">作者点豁免时看到的目标文档修订（必填，与当前快照不一致即拒绝）。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<ImpactItem> WaiveAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string impactItemId,
        string reason, long expectedTargetRevision, CancellationToken cancellation = default);

    /// <summary>
    /// **冻结**：作者选定以哪个改动集为准，取代另一方（仅限 Human）。
    /// </summary>
    /// <remarks>
    /// 同源冲突（两个未清改动集改了同一来源文档、又没有作者取代关系）只能由作者裁决。
    /// 被取代的一方转 <see cref="ChangeSetStatus.Superseded"/> 留作历史，其中未清（非 Synchronized、非 Waived）
    /// 的目标并入胜出一方（同一次 append；胜出方已有账项的目标不再重复登记，仍按胜出方意图等待复核），
    /// 冲突标记随取代关系解除。requestId 幂等按规范载荷指纹判定。
    /// </remarks>
    /// <param name="requestId">幂等键。</param>
    /// <param name="caller">调用者（必须 Human）。</param>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="winningChangeSetId">作者选定为准的改动集。</param>
    /// <param name="supersededChangeSetId">被取代（转为历史）的改动集。</param>
    /// <param name="reason">作者裁决理由（审计用）。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<ChangeSet> SupersedeAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        string winningChangeSetId, string supersededChangeSetId, string reason,
        CancellationToken cancellation = default);
}
