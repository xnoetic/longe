using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Longe.Core;

namespace Longe.Expedition.Definitions;

/// <summary>远征服务端点与存储操作使用的稳定领域错误码。</summary>
public static class ExpeditionErrorCodes
{
    /// <summary>裁定写入发生 Revision 并发冲突（CAS 拒绝，不静默覆盖）。</summary>
    public const string VerdictConflict = "expedition/verdict-conflict";

    /// <summary>驻地布局写入发生 Revision 并发冲突（CAS 拒绝，不静默合并）。</summary>
    public const string LayoutConflict = "expedition/layout-conflict";

    /// <summary>驻地布局记录体积超出 256 KiB 上限。</summary>
    public const string LayoutTooLarge = "expedition/layout-too-large";

    /// <summary>驻地布局结构不合法，整条拒绝。</summary>
    public const string LayoutInvalid = "expedition/layout-invalid";

    /// <summary>玩家显示与音效偏好写入发生 Revision 并发冲突。</summary>
    public const string PlayerConflict = "expedition/player-conflict";

    /// <summary>玩家显示与音效偏好字段值不合法。</summary>
    public const string PlayerInvalid = "expedition/player-invalid";

    /// <summary>蓝图未通过封闭 schema 或部件/描边校验。</summary>
    public const string BlueprintInvalid = "expedition/blueprint-invalid";

    /// <summary>蓝图写入或状态转移发生冲突。</summary>
    public const string BlueprintConflict = "expedition/blueprint-conflict";

    /// <summary>官方模板或插件贡献模板内容 digest 与清单不一致。</summary>
    public const string TemplateDigestMismatch = "expedition/template-digest-mismatch";

    /// <summary>施工申请状态不是 pending 或已被并发处理。</summary>
    public const string ProposalConflict = "expedition/proposal-conflict";

    /// <summary>同一会话提交施工申请超过每分钟 3 次的频率上限。</summary>
    public const string ProposalRateLimited = "expedition/proposal-rate-limited";

    /// <summary>目标施工申请或蓝图不存在。</summary>
    public const string ProposalNotFound = "expedition/proposal-not-found";

    /// <summary>哨兵立即执行（run-now）仍在 10 秒冷却节流窗口内。</summary>
    public const string SensorRateLimited = "expedition/sensor-rate-limited";

    /// <summary>请求的哨兵配方不存在。</summary>
    public const string SensorNotFound = "expedition/sensor-not-found";

    /// <summary>哨兵配方非法、包含敏感字段或违反只读策略。</summary>
    public const string SensorInvalid = "expedition/sensor-invalid";

    /// <summary>仅主调度宿主可创建或调度哨兵定时任务。</summary>
    public const string SensorNotPrimary = "expedition/sensor-not-primary";

    /// <summary>哨兵配方更新发生 Revision 并发冲突（CAS 拒绝）。</summary>
    public const string SensorConflict = "expedition/sensor-conflict";
}

/// <summary>携带稳定 <c>expedition/*</c> 远程错误码与可选结构化详情的远征领域异常。</summary>
public sealed class ExpeditionDomainException(
    string code,
    string message,
    JsonObject? remoteDetails = null,
    Exception? inner = null) : Exception($"[{code}] {message}", inner), IRemoteMarkedFailure
{
    /// <summary>稳定领域错误码（即 <see cref="IRemoteMarkedFailure.RemoteCode"/>）。</summary>
    public string Code { get; } = code;

    /// <inheritdoc />
    public string RemoteCode => Code;

    /// <inheritdoc />
    public JsonObject? RemoteDetails { get; } = remoteDetails;
}

/// <summary>单会话按真实 token 分类统计的四桶消耗（灯油）。</summary>
/// <param name="UncachedInput">未命中缓存的输入 token 数（新油）。</param>
/// <param name="Output">输出 token 数（精炼，含推理）。</param>
/// <param name="CacheRead">缓存读取 token 数（回用）。</param>
/// <param name="CacheWrite">缓存写入 token 数（封存/点火）。</param>
public sealed record ExpeditionOilBuckets(
    long UncachedInput,
    long Output,
    long CacheRead,
    long CacheWrite)
{
    /// <summary>空灯油桶。</summary>
    public static ExpeditionOilBuckets Zero { get; } = new(0, 0, 0, 0);

    /// <summary>四桶合计 token 数。</summary>
    [JsonIgnore]
    public long Total => UncachedInput + Output + CacheRead + CacheWrite;
}

/// <summary>单会话出招命中、工具失败与命令非零退出计数。</summary>
/// <param name="Hits">工具调用成功返回次数。</param>
/// <param name="Misses">工具返回失败结果的次数。</param>
/// <param name="NonZeroExits">Shell/命令工具返回非零退出码的次数。</param>
public sealed record ExpeditionStrikeCounts(
    long Hits,
    long Misses,
    long NonZeroExits)
{
    /// <summary>空出招统计。</summary>
    public static ExpeditionStrikeCounts Zero { get; } = new(0, 0, 0);
}

/// <summary>单会话在 logbook 里的派生终态与计数摘要（永不包含对话、提示词、工具输出或 diff 正文）。</summary>
public sealed record ExpeditionRunSummary
{
    /// <summary>会话持久 ID。</summary>
    public required string SessionId { get; init; }

    /// <summary>会话标题（可空）。</summary>
    public string? Title { get; init; }

    /// <summary>会话起始工作目录。</summary>
    public string? Cwd { get; init; }

    /// <summary>所属工作区标识。</summary>
    public string? WorkspaceId { get; init; }

    /// <summary>初始职业预设 ID。</summary>
    public string? PresetId { get; init; }

    /// <summary>最近观察到的模型路由（provider）。</summary>
    public string? ModelProvider { get; init; }

    /// <summary>最近观察到的模型 ID。</summary>
    public string? ModelId { get; init; }

    /// <summary>最近观察到的推理强度（蓄力）。</summary>
    public string? ReasoningEffort { get; init; }

    /// <summary>会话创建时间（UTC Unix 毫秒）。</summary>
    public long CreatedAt { get; init; }

    /// <summary>最近一次已完结事件或回合结束时间（UTC Unix 毫秒）。</summary>
    public long EndedAt { get; init; }

    /// <summary>记录写入时固化的本机 IANA 时区 ID，用于稳定月份归属。</summary>
    public required string BucketTimeZone { get; init; }

    /// <summary>已结回合数（幂等计数）。</summary>
    public long Turns { get; init; }

    /// <summary>已关闭步骤数。</summary>
    public long Steps { get; init; }

    /// <summary>四桶互斥 token 计数。</summary>
    public ExpeditionOilBuckets Oil { get; init; } = ExpeditionOilBuckets.Zero;

    /// <summary>模型请求累计耗时（毫秒）。</summary>
    public long LlmMs { get; init; }

    /// <summary>工具调用累计耗时（毫秒）。</summary>
    public long ToolMs { get; init; }

    /// <summary>首 token 延迟累计耗时（毫秒）。</summary>
    public long TtftMs { get; init; }

    /// <summary>具备有效 TTFT 测量的步骤数。</summary>
    public long TtftSteps { get; init; }

    /// <summary>解码阶段累计耗时（毫秒）。</summary>
    public long DecodeMs { get; init; }

    /// <summary>计入解码吞吐的输出 token 数。</summary>
    public long DecodeTokens { get; init; }

    /// <summary>工具调用总数。</summary>
    public long ToolCalls { get; init; }

    /// <summary>出招命中、失手与非零退出统计。</summary>
    public ExpeditionStrikeCounts Strikes { get; init; } = ExpeditionStrikeCounts.Zero;

    /// <summary>按工具名分组的调用次数。</summary>
    public IReadOnlyDictionary<string, long> ToolCallsByName { get; init; }
        = new Dictionary<string, long>(StringComparer.Ordinal);

    /// <summary>按工具失败码分组的失败次数。</summary>
    public IReadOnlyDictionary<string, long> ToolFailures { get; init; }
        = new Dictionary<string, long>(StringComparer.Ordinal);

    /// <summary>按模型失败码分组的模型故障次数。</summary>
    public IReadOnlyDictionary<string, long> Monsters { get; init; }
        = new Dictionary<string, long>(StringComparer.Ordinal);

    /// <summary>上下文压缩次数。</summary>
    public long Compactions { get; init; }

    /// <summary>是否启动过带父会话谱系的子随从。</summary>
    public bool HasSubagent { get; init; }

    /// <summary>最近一个回合结束类别。</summary>
    public TurnEndKind? LastEndKind { get; init; }

    /// <summary>会话是否在工作区注册表中已归档。</summary>
    public bool Archived { get; init; }

    /// <summary>会话查询时是否处于 live 内存态。</summary>
    public bool Live { get; init; }

    /// <summary>该会话已折入摘要的最高事件位置。</summary>
    public long LastSeq { get; init; }
}

/// <summary>logbook 查询返回的语料覆盖情况说明。</summary>
/// <param name="Total">总纳入摘要的会话数（等于 Live + Cold + Archived 的互斥划分，具体由是否活跃/归档决定）。</param>
/// <param name="Live">活跃中未归档会话数。</param>
/// <param name="Cold">非活跃未归档冷会话数。</param>
/// <param name="Archived">已归档会话数（默认纳入账本统计）。</param>
/// <param name="Rebuilding">是否正在全量清空并重建派生 logbook。</param>
/// <param name="ReadAt">本次读数生成时刻（UTC）。</param>
/// <param name="BucketTimeZone">默认时间分桶 IANA 时区。</param>
/// <param name="RetentionMonths">按月明细默认保留月数（默认 24）。</param>
public sealed record ExpeditionLogCoverage(
    int Total,
    int Live,
    int Cold,
    int Archived,
    bool Rebuilding,
    DateTimeOffset ReadAt,
    string BucketTimeZone,
    int RetentionMonths);

/// <summary>logbook 列表查询过滤条件。</summary>
/// <param name="WorkspaceId">按工作区过滤。</param>
/// <param name="PresetId">按职业预设过滤。</param>
/// <param name="IncludeArchived">是否包含已归档会话（默认包含）。</param>
/// <param name="Limit">分页单页上限。</param>
public sealed record ExpeditionLogFilter(
    string? WorkspaceId = null,
    string? PresetId = null,
    bool IncludeArchived = true,
    int? Limit = null);

/// <summary>logbook 查询请求。</summary>
/// <param name="Volume">查询册别（runs 等）。</param>
/// <param name="Filter">过滤条件。</param>
/// <param name="Cursor">分页游标。</param>
public sealed record ExpeditionLogQuery(
    string Volume = "runs",
    ExpeditionLogFilter? Filter = null,
    string? Cursor = null);

/// <summary>logbook 查询分页响应。</summary>
/// <param name="Items">当前页会话摘要列表。</param>
/// <param name="NextCursor">下一页游标；无更多数据为 <see langword="null"/>。</param>
/// <param name="Coverage">语料覆盖说明。</param>
public sealed record ExpeditionLogPage(
    IReadOnlyList<ExpeditionRunSummary> Items,
    string? NextCursor,
    ExpeditionLogCoverage Coverage);

/// <summary>按写入时固化时区切分的单个自然月汇总（YYYY-MM）。</summary>
public sealed record ExpeditionMonthlyGroup
{
    /// <summary>本地年月键，格式为 YYYY-MM。</summary>
    public required string Month { get; init; }

    /// <summary>该月活跃/结转会话数。</summary>
    public int Sessions { get; init; }

    /// <summary>该月四桶灯油汇总。</summary>
    public ExpeditionOilBuckets Oil { get; init; } = ExpeditionOilBuckets.Zero;

    /// <summary>该月模型累计耗时（毫秒）。</summary>
    public long LlmMs { get; init; }

    /// <summary>该月工具累计耗时（毫秒）。</summary>
    public long ToolMs { get; init; }

    /// <summary>该月工具调用数。</summary>
    public long ToolCalls { get; init; }

    /// <summary>该月出招计数。</summary>
    public ExpeditionStrikeCounts Strikes { get; init; } = ExpeditionStrikeCounts.Zero;

    /// <summary>该月遭遇的模型失败码汇总。</summary>
    public IReadOnlyDictionary<string, long> Monsters { get; init; }
        = new Dictionary<string, long>(StringComparer.Ordinal);

    /// <summary>该月触发压缩次数。</summary>
    public long Compactions { get; init; }
}

/// <summary>月报聚合结果。</summary>
/// <param name="Groups">倒序排列的月份卡片列表（不含空月）。</param>
/// <param name="Totals">纳入本次统计的全量月汇总。</param>
/// <param name="Coverage">语料覆盖情况。</param>
/// <param name="BucketTimeZone">主要分桶时区 ID。</param>
/// <param name="ReadAt">本次聚合时刻。</param>
public sealed record ExpeditionMonthlyReport(
    IReadOnlyList<ExpeditionMonthlyGroup> Groups,
    ExpeditionMonthlyGroup Totals,
    ExpeditionLogCoverage Coverage,
    string BucketTimeZone,
    DateTimeOffset ReadAt);

/// <summary>「职业 × 武器 × 可选蓄力」交叉统计单元格。</summary>
public sealed record ExpeditionCrossCell
{
    /// <summary>输出平均值的最小通关样本门槛。</summary>
    public const int MinSamples = 5;

    /// <summary>职业预设 ID（<c>class:&lt;presetId&gt;</c>）。</summary>
    public required string ClassId { get; init; }

    /// <summary>模型武器标识（<c>provider/model</c>）。</summary>
    public required string WeaponKey { get; init; }

    /// <summary>可选推理蓄力档。</summary>
    public string? EffortId { get; init; }

    /// <summary>经玩家权威裁定为通关的样本数。</summary>
    public int ClearedSamples { get; init; }

    /// <summary>样本不足 5 条时为 <see langword="true"/>，此时平均值字段保持为 <see langword="null"/>。</summary>
    public bool InsufficientSamples { get; init; }

    /// <summary>单次通关平均灯油；样本不足时恒为 <see langword="null"/>。</summary>
    public double? AvgOil { get; init; }

    /// <summary>单次通关平均耗时（毫秒）；样本不足时恒为 <see langword="null"/>。</summary>
    public double? AvgDurationMs { get; init; }

    /// <summary>单次通关平均出招数；样本不足时恒为 <see langword="null"/>。</summary>
    public double? AvgToolCalls { get; init; }
}

/// <summary>「职业 × 武器」交叉统计响应（严格按名称排序，不含名次或通关率）。</summary>
/// <param name="Cells">按职业与武器序排列的统计单元格。</param>
/// <param name="MinSamples">最小有效样本阈值（固定为 5）。</param>
/// <param name="Coverage">语料覆盖情况。</param>
/// <param name="ReadAt">读数生成时刻。</param>
public sealed record ExpeditionCrossReport(
    IReadOnlyList<ExpeditionCrossCell> Cells,
    int MinSamples,
    ExpeditionLogCoverage Coverage,
    DateTimeOffset ReadAt);

/// <summary>玩家对单次远征会话做出的权威落锤裁定。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExpeditionVerdictKind>))]
public enum ExpeditionVerdictKind
{
    /// <summary>通关。</summary>
    [JsonStringEnumMemberName("cleared")]
    Cleared,

    /// <summary>部分完成。</summary>
    [JsonStringEnumMemberName("partial")]
    Partial,

    /// <summary>失败 / 作废。</summary>
    [JsonStringEnumMemberName("failed")]
    Failed,
}

/// <summary>存储在 <c>expedition-verdicts</c> 的单条权威裁定记录。</summary>
/// <param name="SessionId">目标会话 ID。</param>
/// <param name="Verdict">玩家选择的裁定结果；撤销清空时为 <see langword="null"/>。</param>
/// <param name="Note">可选玩家备忘。</param>
/// <param name="Revision">单调递增的 CAS 修订号。</param>
/// <param name="UpdatedAt">最近一次玩家落锤或改判时间。</param>
public sealed record ExpeditionVerdictRecord(
    string SessionId,
    ExpeditionVerdictKind? Verdict,
    string? Note,
    long Revision,
    DateTimeOffset UpdatedAt);

/// <summary>受白名单约束的 16 枚见闻奖章及独立「接线员」奖章的唯一事实源枚举。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExpeditionMedalSource>))]
public enum ExpeditionMedalSource
{
    /// <summary>第一次在远征里成功派发冒险者（embark）。</summary>
    [JsonStringEnumMemberName("embark")]
    Embark,

    /// <summary>第一次由玩家落锤裁定。</summary>
    [JsonStringEnumMemberName("verdictPut")]
    VerdictPut,

    /// <summary>第一次经历上下文压缩。</summary>
    [JsonStringEnumMemberName("compactionEnd")]
    CompactionEnd,

    /// <summary>第一次召唤带父会话的子随从。</summary>
    [JsonStringEnumMemberName("subagentStarted")]
    SubagentStarted,

    /// <summary>第一次从插件市场启用第三方插件。</summary>
    [JsonStringEnumMemberName("marketPluginEnabled")]
    MarketPluginEnabled,

    /// <summary>第一次接入 MCP 服务。</summary>
    [JsonStringEnumMemberName("mcpAttached")]
    McpAttached,

    /// <summary>第一次往技能书库添加用户技能。</summary>
    [JsonStringEnumMemberName("userSkillAdded")]
    UserSkillAdded,

    /// <summary>第一次使用非内建自定义职业预设出发。</summary>
    [JsonStringEnumMemberName("customPresetUsed")]
    CustomPresetUsed,

    /// <summary>第一次新建工作区（开疆）。</summary>
    [JsonStringEnumMemberName("workspaceCreated")]
    WorkspaceCreated,

    /// <summary>项目工作区第一次命中 AGENTS.md 规范。</summary>
    [JsonStringEnumMemberName("workspaceInstructionDetected")]
    WorkspaceInstructionDetected,

    /// <summary>第一次创建非内建定时任务。</summary>
    [JsonStringEnumMemberName("nonBuiltinScheduleCreated")]
    NonBuiltinScheduleCreated,

    /// <summary>第一次为会话设立长期目标。</summary>
    [JsonStringEnumMemberName("goalSet")]
    GoalSet,

    /// <summary>第一次启用会议主持模式。</summary>
    [JsonStringEnumMemberName("meetingSessionCreated")]
    MeetingSessionCreated,

    /// <summary>第一次成功生成图片或视频媒体产物。</summary>
    [JsonStringEnumMemberName("mediaGenerated")]
    MediaGenerated,

    /// <summary>第一次在营地活跃时查看扎营看护面板。</summary>
    [JsonStringEnumMemberName("encampmentWatched")]
    EncampmentWatched,

    /// <summary>第一次在团队远征中通过验证命令。</summary>
    [JsonStringEnumMemberName("teamVerificationPassed")]
    TeamVerificationPassed,

    /// <summary>G21：第一次给蓝图建筑接上数据源且拿到至少一次成功读数（不归属四册）。</summary>
    [JsonStringEnumMemberName("sensorAttached")]
    SensorAttached,
}

/// <summary>单枚已获得见闻奖章记录（未获得的奖章不在存储里出现）。</summary>
/// <param name="Id">稳定奖章 ID。</param>
/// <param name="Volume">所属册名（接线员为 <c>standalone</c>）。</param>
/// <param name="AwardedAt">首次触发该真实事实的时刻。</param>
/// <param name="Source">白名单事实源。</param>
/// <param name="SessionId">关联会话 ID（若事实来自全局配置则可空）。</param>
public sealed record ExpeditionMedalRecord(
    string Id,
    string Volume,
    DateTimeOffset AwardedAt,
    ExpeditionMedalSource Source,
    string? SessionId = null);

/// <summary>见闻奖章全量状态快照。</summary>
/// <param name="Unlocked">已获得奖章列表。</param>
/// <param name="ReadAt">读数时间。</param>
/// <param name="Coverage">所依据的 logbook 覆盖状态。</param>
public sealed record ExpeditionMedalsReport(
    IReadOnlyList<ExpeditionMedalRecord> Unlocked,
    DateTimeOffset ReadAt,
    ExpeditionLogCoverage Coverage);

/// <summary>离营战报信件中的单条真实事件摘要。</summary>
/// <param name="SessionId">会话 ID。</param>
/// <param name="Title">会话显示标题。</param>
/// <param name="Seq">对应的会话事件序列水位。</param>
/// <param name="OccurredAt">发生时间。</param>
/// <param name="OutcomeKind">事实三态词：awaiting-verdict / judged / interrupted。</param>
/// <param name="Verdict">若已裁定，携带当前权威裁定。</param>
public sealed record ExpeditionAwayItem(
    string SessionId,
    string Title,
    long Seq,
    DateTimeOffset OccurredAt,
    string OutcomeKind,
    ExpeditionVerdictKind? Verdict = null);

/// <summary>存储在 <c>expedition-acks</c> 的单会话已确认读信水位。</summary>
/// <param name="SessionId">会话 ID。</param>
/// <param name="Seq">单调不减的已确认序列号。</param>
/// <param name="UpdatedAt">确认时间。</param>
public sealed record ExpeditionAwayAckRecord(
    string SessionId,
    long Seq,
    DateTimeOffset UpdatedAt);

/// <summary>邮箱（离营战报信）返回快照。</summary>
/// <param name="Items">自上次确认以来的会话事件清单。</param>
/// <param name="NeedsYouSessionIds">当前处于停手等你处理状态的会话 ID 列表。</param>
/// <param name="LastAckAt">最近一次开箱确认时间。</param>
/// <param name="Watermarks">当前按会话记录的已确认水位表。</param>
/// <param name="ReadAt">本次读取时间。</param>
public sealed record ExpeditionAwaySnapshot(
    IReadOnlyList<ExpeditionAwayItem> Items,
    IReadOnlyList<string> NeedsYouSessionIds,
    DateTimeOffset? LastAckAt,
    IReadOnlyList<ExpeditionAwayAckRecord> Watermarks,
    DateTimeOffset ReadAt);

/// <summary>布局最近历史修订的轻量摘要（最多保留 5 条，不含完整布局载荷）。</summary>
/// <param name="Revision">修订号。</param>
/// <param name="UpdatedAt">提交时间。</param>
/// <param name="UpdatedBy">提交设备或窗口短标识。</param>
/// <param name="Summary">装饰数量/修改简要摘要。</param>
public sealed record ExpeditionLayoutRevisionSummary(
    long Revision,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    string Summary);

/// <summary>按显示模式分区的驻地权威布局记录。</summary>
/// <param name="Mode">所属模式分区，当前为 <c>expedition</c>。</param>
/// <param name="LayoutVersion">布局 schema 版本（v2 起步）。</param>
/// <param name="Revision">单调递增的 CAS 修订号。</param>
/// <param name="UpdatedAt">最后更新时刻。</param>
/// <param name="UpdatedBy">提交本次布局的设备/窗口短标识。</param>
/// <param name="Layout">已通过 schema 与 256 KiB 上限校验的 v2 布局 JSON。</param>
/// <param name="History">最近 5 次历史修订摘要。</param>
public sealed record ExpeditionLayoutRecord(
    string Mode,
    int LayoutVersion,
    long Revision,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    JsonElement Layout,
    IReadOnlyList<ExpeditionLayoutRevisionSummary> History);

/// <summary>远征演出等级与全局音效偏好值（只作用于远征模式）。</summary>
/// <param name="Level">演出档位：<c>full</c>、<c>reduced</c> 或 <c>off</c>。</param>
/// <param name="FxLow">是否启用低特效（与演出档位正交）。</param>
/// <param name="Sound">音效全局开关：<c>on</c> 或 <c>off</c>。</param>
/// <param name="Volume">单一音量（0 到 100，默认 60）。</param>
public sealed record ExpeditionShowPreferences(
    string Level,
    bool FxLow,
    string Sound,
    int Volume)
{
    /// <summary>按设计稿规定的出厂默认偏好（完整档、低特效关、音效开、音量 60）。</summary>
    public static ExpeditionShowPreferences Default { get; } = new("full", false, "on", 60);
}

/// <summary>存储在 <c>expedition-player</c> 的权威偏好记录。</summary>
/// <param name="Key">偏好记录键（例如 <c>display</c>）。</param>
/// <param name="Revision">CAS 修订号。</param>
/// <param name="UpdatedAt">最后更新时间。</param>
/// <param name="Preferences">偏好内容。</param>
public sealed record ExpeditionPlayerRecord(
    string Key,
    long Revision,
    DateTimeOffset UpdatedAt,
    ExpeditionShowPreferences Preferences)
{
    /// <summary>可选持久化见闻奖章映射（仅内部奖章账本记录 <c>_medals</c> 使用，普通偏好记录保持 <see langword="null"/>）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, ExpeditionMedalRecord>? UnlockedMedals { get; init; }
}

/// <summary>蓝图可拼装对象类别。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExpeditionBlueprintKind>))]
public enum ExpeditionBlueprintKind
{
    /// <summary>营地建筑。</summary>
    [JsonStringEnumMemberName("building")]
    Building,

    /// <summary>跟随宠物。</summary>
    [JsonStringEnumMemberName("pet")]
    Pet,

    /// <summary>成果田作物外观。</summary>
    [JsonStringEnumMemberName("crop")]
    Crop,
}

/// <summary>蓝图生命周期状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExpeditionBlueprintStatus>))]
public enum ExpeditionBlueprintStatus
{
    /// <summary>草稿（或待审建议），未落地渲染。</summary>
    [JsonStringEnumMemberName("draft")]
    Draft,

    /// <summary>玩家显式确认后已落地。</summary>
    [JsonStringEnumMemberName("confirmed")]
    Confirmed,

    /// <summary>已退役，保留历史但不参与渲染。</summary>
    [JsonStringEnumMemberName("retired")]
    Retired,
}

/// <summary>蓝图单个封闭部件库引用。</summary>
/// <param name="Part">格式为 <c>&lt;类别&gt;/&lt;材质&gt;</c> 的封闭部件名。</param>
/// <param name="X">相对原点横坐标格数。</param>
/// <param name="Y">相对原点纵坐标格数。</param>
/// <param name="W">占用宽度格数。</param>
/// <param name="H">占用高度格数。</param>
public sealed record ExpeditionBlueprintPart(string Part, int X, int Y, int W, int H);

/// <summary>蓝图可选自绘像素块（最大 48×48）。</summary>
/// <param name="W">像素宽度（1..48）。</param>
/// <param name="H">像素高度（1..48）。</param>
/// <param name="Rows">共 <paramref name="H"/> 行，每行 <paramref name="W"/> 个调色板字符（透明为 <c>.</c>），外框必须具备暗色描边。</param>
public sealed record ExpeditionBlueprintPixel(int W, int H, IReadOnlyList<string> Rows);

/// <summary>蓝图在营地网格上的放置锚点与占地。</summary>
/// <param name="Anchor">已登记锚点名（如 yard-side、camp-edge）。</param>
/// <param name="W">占地格宽。</param>
/// <param name="H">占地格高。</param>
public sealed record ExpeditionBlueprintPlacement(string Anchor, int W, int H);

/// <summary>外链型建筑跳转声明（仅允许 http/https，绝不内嵌 iframe）。</summary>
/// <param name="Label">按钮文案。</param>
/// <param name="Href">安全跳转 URL。</param>
public sealed record ExpeditionBlueprintExternal(string Label, string Href);

/// <summary>建筑将真实出招关联到工作状态的规则类别。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExpeditionBlueprintRuleKind>))]
public enum ExpeditionBlueprintRuleKind
{
    /// <summary>按工具族归属（如 pact/git/shell）。</summary>
    [JsonStringEnumMemberName("tool-family")]
    ToolFamily,

    /// <summary>按精确工具名匹配。</summary>
    [JsonStringEnumMemberName("tool-name")]
    ToolName,

    /// <summary>按工作区标识匹配。</summary>
    [JsonStringEnumMemberName("workspace")]
    Workspace,
}

/// <summary>单条纯显示用途的出招归属规则。</summary>
/// <param name="Kind">匹配规则类别。</param>
/// <param name="Value">目标匹配值。</param>
public sealed record ExpeditionBlueprintRule(ExpeditionBlueprintRuleKind Kind, string Value);

/// <summary>符合 <c>longe.expedition.blueprint/v1</c> 的封闭数据蓝图定义（禁止任何脚本/HTML 字段）。</summary>
public sealed record ExpeditionBlueprintDocument
{
    /// <summary>封闭 schema 常量标识。</summary>
    public const string CurrentSchema = "longe.expedition.blueprint/v1";

    /// <summary>Schema 版本标识，固定为 <see cref="CurrentSchema"/>。</summary>
    public string Schema { get; init; } = CurrentSchema;

    /// <summary>全小写反向域名蓝图 ID。</summary>
    public required string Id { get; init; }

    /// <summary>对象类别。</summary>
    public ExpeditionBlueprintKind Kind { get; init; }

    /// <summary>显示名称（纯文本）。</summary>
    public required string Name { get; init; }

    /// <summary>引用的封闭部件序列（最多 32 项）。</summary>
    public IReadOnlyList<ExpeditionBlueprintPart> Parts { get; init; } = [];

    /// <summary>可选自绘像素叠加块。</summary>
    public ExpeditionBlueprintPixel? Pixel { get; init; }

    /// <summary>营地锚点与占地。</summary>
    public required ExpeditionBlueprintPlacement Placement { get; init; }

    /// <summary>可选外链跳转按钮声明（只支持 http/https）。</summary>
    public ExpeditionBlueprintExternal? External { get; init; }

    /// <summary>建筑关联的只读数据源配方 ID（可选）。</summary>
    public string? Source { get; init; }

    /// <summary>仅用于看板展示的受限字段映射（最多 4 项）。</summary>
    public IReadOnlyList<SensorFieldMapping> Fields { get; init; } = [];

    /// <summary>纯显示用出招归属规则列表。</summary>
    public IReadOnlyList<ExpeditionBlueprintRule> Rules { get; init; } = [];
}

/// <summary>蓝图单条结构化校验错误。</summary>
/// <param name="Path">失败字段路径。</param>
/// <param name="Code">稳定错误码。</param>
public sealed record ExpeditionBlueprintValidationError(string Path, string Code);

/// <summary>蓝图校验结果。</summary>
/// <param name="Ok">是否通过全部封闭 schema、部件与描边规则。</param>
/// <param name="Errors">拒绝时的错误列表；通过时恒为空。</param>
public sealed record ExpeditionBlueprintValidationResult(
    bool Ok,
    IReadOnlyList<ExpeditionBlueprintValidationError> Errors);

/// <summary>蓝图历史版本快照摘要（每蓝图最多保留最近 10 个）。</summary>
/// <param name="Revision">当时版本号。</param>
/// <param name="UpdatedAt">落盘时间。</param>
/// <param name="Document">历史文档。</param>
public sealed record ExpeditionBlueprintRevisionSnapshot(
    long Revision,
    DateTimeOffset UpdatedAt,
    ExpeditionBlueprintDocument Document);

/// <summary>存储在 <c>expedition-blueprints</c> 的蓝图实体。</summary>
public sealed record ExpeditionBlueprintRecord
{
    /// <summary>蓝图唯一 ID。</summary>
    public required string Id { get; init; }

    /// <summary>当前生命周期状态。</summary>
    public ExpeditionBlueprintStatus Status { get; init; }

    /// <summary>当前修订号。</summary>
    public long Revision { get; init; }

    /// <summary>最近变更时间。</summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>蓝图文档内容。</summary>
    public required ExpeditionBlueprintDocument Document { get; init; }

    /// <summary>若由模板衍生，记录来源模板 ID。</summary>
    public string? TemplateId { get; init; }

    /// <summary>来源模板当时的内容 digest（便于提示模板更新但不自动覆盖）。</summary>
    public string? TemplateSha256 { get; init; }

    /// <summary>最近 10 个历史修订。</summary>
    public IReadOnlyList<ExpeditionBlueprintRevisionSnapshot> History { get; init; } = [];
}

/// <summary>已通过 digest 核验与校验的官方或第三方蓝图模板条目。</summary>
/// <param name="TemplateId">模板 ID。</param>
/// <param name="PackageId">贡献包 ID（内建官方模板为 <c>builtin</c>）。</param>
/// <param name="Sha256">已核验通过的小写 sha256。</param>
/// <param name="Document">已校验的蓝图文档。</param>
public sealed record ExpeditionBlueprintTemplateEntry(
    string TemplateId,
    string PackageId,
    string Sha256,
    ExpeditionBlueprintDocument Document);

/// <summary>施工申请当前状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExpeditionConstructionProposalStatus>))]
public enum ExpeditionConstructionProposalStatus
{
    /// <summary>待玩家决定（落地、拒绝或先放着）。</summary>
    [JsonStringEnumMemberName("pending")]
    Pending,

    /// <summary>玩家已显式确认落地。</summary>
    [JsonStringEnumMemberName("accepted")]
    Accepted,

    /// <summary>玩家已拒绝，保留 30 天只读回看后清理。</summary>
    [JsonStringEnumMemberName("rejected")]
    Rejected,
}

/// <summary>施工申请动作类别。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExpeditionConstructionAction>))]
public enum ExpeditionConstructionAction
{
    /// <summary>新建蓝图建筑。</summary>
    [JsonStringEnumMemberName("create")]
    Create,

    /// <summary>修改已有蓝图。</summary>
    [JsonStringEnumMemberName("update")]
    Update,

    /// <summary>拆除/退役已有蓝图。</summary>
    [JsonStringEnumMemberName("remove")]
    Remove,
}

/// <summary>保存在 <c>expedition-construction</c> 的 AI 施工申请卡记录（仅经玩家 confirm 才落地）。</summary>
public sealed record ExpeditionConstructionProposal
{
    /// <summary>幂等请求 ID。</summary>
    public required string RequestId { get; init; }

    /// <summary>发起建议的会话 ID。</summary>
    public required string SessionId { get; init; }

    /// <summary>建议动作类型。</summary>
    public ExpeditionConstructionAction Action { get; init; }

    /// <summary>目标蓝图 ID。</summary>
    public required string TargetBlueprintId { get; init; }

    /// <summary>纯事实变更摘要（如部件数与目标）。</summary>
    public required string Summary { get; init; }

    /// <summary>待审核的完整蓝图（拆除建议时可空）。</summary>
    public ExpeditionBlueprintDocument? Blueprint { get; init; }

    /// <summary>当前审核状态。</summary>
    public ExpeditionConstructionProposalStatus Status { get; init; }

    /// <summary>提交时间。</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>玩家落地或拒绝的决定时间。</summary>
    public DateTimeOffset? DecidedAt { get; init; }

    /// <summary>已拒绝记录的 30 天清理参考时刻。</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>确认落地后写入 <c>expedition-blueprints</c> 产生的版本号。</summary>
    public long? LandedRevision { get; init; }

    /// <summary>用于同内容同 ID 幂等去重的规范化哈希。</summary>
    public string? BlueprintHash { get; init; }
}

/// <summary><c>expedition_blueprint_submit</c> 工具返回的结构化提交回执。</summary>
/// <param name="RequestId">申请 ID（若生成）。</param>
/// <param name="Status">状态：例如 <c>pending-review</c> 或 <c>rejected-invalid</c>。</param>
/// <param name="Errors">未通过校验时返回的结构化错误列表（不写存储）。</param>
public sealed record ExpeditionBlueprintSubmitResult(
    string? RequestId,
    string Status,
    IReadOnlyList<ExpeditionBlueprintValidationError>? Errors = null);
