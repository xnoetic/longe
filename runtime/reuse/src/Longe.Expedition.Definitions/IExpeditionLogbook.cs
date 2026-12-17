using System.Text.Json;

namespace Longe.Expedition.Definitions;

/// <summary>
/// 本机私有的远征历史与见闻只读/派生维护服务（Service Definition）。
/// 按 G10 约束：不暴露任何跨账号/他人（owner/peer/global）查询参数，也不提供自动裁定写入。
/// </summary>
public interface IExpeditionLogbook
{
    /// <summary>分页查询历史远征摘要（默认包含归档会话），附带 live/冷/归档覆盖计数。</summary>
    ValueTask<ExpeditionLogPage> QueryRunsAsync(
        ExpeditionLogQuery query,
        CancellationToken cancellation = default);

    /// <summary>在宿主侧按写入固化时区切分真实自然月账本。</summary>
    /// <param name="months">最多返回的自然月数（缺省 12，上限 36）。</param>
    /// <param name="includeArchived">是否纳入归档会话（月报默认 <see langword="true"/>）。</param>
    /// <param name="cancellation">取消令牌。</param>
    ValueTask<ExpeditionMonthlyReport> QueryMonthlyAsync(
        int? months = null,
        bool includeArchived = true,
        CancellationToken cancellation = default);

    /// <summary>聚合「职业 × 武器 × 可选蓄力」统计，通关样本少于 5 时抑制均值并标注样本不足。</summary>
    ValueTask<ExpeditionCrossReport> QueryCrossAsync(
        IReadOnlyList<string>? classIds = null,
        IReadOnlyList<string>? weaponKeys = null,
        IReadOnlyList<string>? effortIds = null,
        CancellationToken cancellation = default);

    /// <summary>列出当前已获得的见闻奖章列表与对应 logbook 覆盖状态。</summary>
    ValueTask<ExpeditionMedalsReport> GetMedalsAsync(CancellationToken cancellation = default);

    /// <summary>登记一次白名单来源的真实功能使用事件以幂等判定见闻奖章。</summary>
    ValueTask<ExpeditionMedalsReport> RecordMedalFactAsync(
        ExpeditionMedalSource source,
        string? sessionId = null,
        DateTimeOffset? at = null,
        CancellationToken cancellation = default);

    /// <summary>读取指定会话的玩家权威裁定；未裁定返回 <see langword="null"/>。</summary>
    ValueTask<ExpeditionVerdictRecord?> GetVerdictAsync(
        string sessionId,
        CancellationToken cancellation = default);

    /// <summary>列出所有已有玩家权威裁定。</summary>
    ValueTask<IReadOnlyList<ExpeditionVerdictRecord>> ListVerdictsAsync(
        CancellationToken cancellation = default);

    /// <summary>清空派生 <c>expedition-logbook</c> 卷并从持久化会话事件全量重建；重建期间查询标记 rebuilding=true。</summary>
    ValueTask<ExpeditionLogCoverage> RebuildAsync(CancellationToken cancellation = default);

    /// <summary>读取离营期间发生的真实事件清单（邮箱），以及停手等你处理的会话。</summary>
    ValueTask<ExpeditionAwaySnapshot> GetAwayAsync(CancellationToken cancellation = default);

    /// <summary>提交单调递增的离营战报已读水位，更新 <c>expedition-acks</c>。</summary>
    ValueTask<ExpeditionAwayAckRecord> AckAwayAsync(
        string sessionId,
        long seq,
        CancellationToken cancellation = default);
}

/// <summary>
/// 玩家裁定的唯一权威写缝（H4）：只能由受浏览器双闸鉴权保护的 <c>ExpeditionLogbookRemoteFace</c> 调用，
/// 不向模型工具或会话事件观察者提供任何写入能力。
/// </summary>
public interface IExpeditionVerdictWriter
{
    /// <summary>带 CAS 版本期望地落锤或改判玩家裁定；并发不匹配时返回冲突错误。</summary>
    ValueTask<ExpeditionVerdictRecord> PutPlayerVerdictAsync(
        string sessionId,
        ExpeditionVerdictKind? verdict,
        string? note,
        long? expectedRevision,
        CancellationToken cancellation = default);
}

/// <summary>
/// 营地布局同步、演出音效偏好、蓝图库与 AI 施工申请的宿主存储缝。
/// </summary>
public interface IExpeditionCampStore
{
    /// <summary>按显示模式分区读取当前驻地布局；未创建时返回 <see langword="null"/>。</summary>
    ValueTask<ExpeditionLayoutRecord?> GetLayoutAsync(
        string mode,
        CancellationToken cancellation = default);

    /// <summary>校验并保存按模式分区的驻地布局（CAS + 256 KiB 体积上限 + 保留近 5 次历史摘要）。</summary>
    ValueTask<ExpeditionLayoutRecord> PutLayoutAsync(
        string mode,
        JsonElement layout,
        long? expectedRevision,
        string? updatedBy = null,
        CancellationToken cancellation = default);

    /// <summary>读取远征玩家偏好记录（演出等级、低特效与全局音效开关）。</summary>
    ValueTask<ExpeditionPlayerRecord> GetPlayerAsync(
        string key = "display",
        CancellationToken cancellation = default);

    /// <summary>以 CAS 语义更新远征玩家偏好设置。</summary>
    ValueTask<ExpeditionPlayerRecord> PutPlayerAsync(
        string key,
        ExpeditionShowPreferences preferences,
        long? expectedRevision,
        CancellationToken cancellation = default);

    /// <summary>使用与前端完全同构的封闭规则校验一份蓝图 JSON。</summary>
    ExpeditionBlueprintValidationResult ValidateBlueprint(JsonElement rawBlueprint);

    /// <summary>列出所有已通过 digest 与校验的官方及第三方包蓝图模板。</summary>
    ValueTask<IReadOnlyList<ExpeditionBlueprintTemplateEntry>> ListTemplatesAsync(
        CancellationToken cancellation = default);

    /// <summary>列出已保存的玩家蓝图（包含确认、草稿与退役记录）。</summary>
    ValueTask<IReadOnlyList<ExpeditionBlueprintRecord>> ListBlueprintsAsync(
        CancellationToken cancellation = default);

    /// <summary>按 ID 读取单份已保存的玩家蓝图。</summary>
    ValueTask<ExpeditionBlueprintRecord?> GetBlueprintAsync(
        string id,
        CancellationToken cancellation = default);

    /// <summary>列出 AI 提交的施工申请卡，按时间倒序排列。</summary>
    ValueTask<IReadOnlyList<ExpeditionConstructionProposal>> ListProposalsAsync(
        CancellationToken cancellation = default);

    /// <summary>
    /// 供模型工具调用提交一条待审核施工建议：校验失败直接拒绝且不写存储；
    /// 成功只在 <c>expedition-construction</c> 写入 pending 记录，绝不直接改写已落地蓝图或布局。
    /// </summary>
    ValueTask<ExpeditionBlueprintSubmitResult> SubmitProposalAsync(
        string sessionId,
        JsonElement rawPayload,
        string? requestId = null,
        CancellationToken cancellation = default);

    /// <summary>玩家显式点击确认落地一条 pending 施工申请（重复调用按 requestId 幂等）。</summary>
    ValueTask<ExpeditionBlueprintRecord?> AcceptProposalAsync(
        string requestId,
        CancellationToken cancellation = default);

    /// <summary>玩家拒绝一条施工申请，标记为终态 rejected 并保留 30 天供回看。</summary>
    ValueTask<ExpeditionConstructionProposal> RejectProposalAsync(
        string requestId,
        CancellationToken cancellation = default);

    /// <summary>将已落地蓝图退役为不渲染状态（保留历史）。</summary>
    ValueTask<ExpeditionBlueprintRecord> RetireBlueprintAsync(
        string blueprintId,
        CancellationToken cancellation = default);
}
