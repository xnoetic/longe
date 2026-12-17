using Longe.Expedition.Definitions;

namespace Longe.Expedition.Logbook;

/// <summary>
/// <c>expedition-logbook</c> 域内的统一包装记录（承载单会话派生摘要或全局见闻奖章表）。
/// </summary>
internal sealed record ExpeditionLogbookRecord
{
    public const string KindSession = "session";
    public const string KindMedals = "medals";

    public required string RecordKind { get; init; }

    public ExpeditionSessionLedgerRecord? Session { get; init; }

    public ExpeditionMedalsLedgerRecord? Medals { get; init; }
}

/// <summary>
/// 单会话在 <c>expedition-logbook</c> 中的持久化派生状态，含幂等水位、月度分桶与进行中步骤/工具起始时间戳。
/// </summary>
internal sealed record ExpeditionSessionLedgerRecord
{
    public required ExpeditionRunSummary Summary { get; init; }

    /// <summary>已幂等计入回合数的 turn 序号集合。</summary>
    public HashSet<long> SeenTurns { get; init; } = [];

    /// <summary>按写时固化时区切分的单会话自然月贡献（键为 YYYY-MM）。</summary>
    public Dictionary<string, ExpeditionMonthlyBucketContribution> MonthlyBuckets { get; init; }
        = new(StringComparer.Ordinal);

    /// <summary>未完结步骤（turn/step key）起始毫秒时间戳。</summary>
    public Dictionary<string, long> OpenStepStartsMs { get; init; }
        = new(StringComparer.Ordinal);

    /// <summary>已收到首片 assistant chunk 的步骤首 token 毫秒时间戳。</summary>
    public Dictionary<string, long> OpenStepFirstTokenMs { get; init; }
        = new(StringComparer.Ordinal);

    /// <summary>未完结工具调用所属工具名。</summary>
    public Dictionary<string, string> OpenToolNames { get; init; }
        = new(StringComparer.Ordinal);

    /// <summary>未完结工具调用起始毫秒时间戳。</summary>
    public Dictionary<string, long> OpenToolStartsMs { get; init; }
        = new(StringComparer.Ordinal);

    /// <summary>最近一次值得进入离营邮箱的事件序列号（turn/end 或 request/failed）。</summary>
    public long? LastAttentionSeq { get; init; }

    /// <summary>最近一次值得进入离营邮箱的事件发生时刻。</summary>
    public DateTimeOffset? LastAttentionAt { get; init; }

    /// <summary>最近一次离营事件的原始类别（<c>turn/end</c> 或 <c>request/failed</c>）。</summary>
    public string? LastAttentionEventKind { get; init; }

    /// <summary>会话当前是否处于暂停等待玩家接手（needsYou）状态。</summary>
    public bool NeedsAttention { get; init; }

    /// <summary>当前未闭环的活跃步骤 key（turn/step），供无 turn/step 的 <c>assistant/message</c> 闭合 LLM 耗时。</summary>
    public string? OpenStepKey { get; init; }
}

/// <summary>
/// 单会话在某个自然月内产生的可叠加消耗与计数贡献。
/// </summary>
internal sealed record ExpeditionMonthlyBucketContribution
{
    public required string Month { get; init; }

    public ExpeditionOilBuckets Oil { get; init; } = ExpeditionOilBuckets.Zero;

    public long LlmMs { get; init; }

    public long ToolMs { get; init; }

    public long ToolCalls { get; init; }

    public ExpeditionStrikeCounts Strikes { get; init; } = ExpeditionStrikeCounts.Zero;

    public Dictionary<string, long> Monsters { get; init; }
        = new(StringComparer.Ordinal);

    public long Compactions { get; init; }
}

/// <summary>
/// <c>expedition-logbook</c> 域内存储的见闻奖章账本（键固定为 <c>_medals</c>）。
/// </summary>
internal sealed record ExpeditionMedalsLedgerRecord
{
    public Dictionary<string, ExpeditionMedalRecord> Unlocked { get; init; }
        = new(StringComparer.Ordinal);
}

/// <summary>
/// 官方内建蓝图模板目录索引文件（<c>blueprints/builtin/index.json</c>）的反序列化模型。
/// </summary>
internal sealed record BuiltinTemplateIndexManifest
{
    public required string Schema { get; init; }

    public required string PackageId { get; init; }

    public IReadOnlyList<BuiltinTemplateIndexItem> Templates { get; init; } = [];
}

/// <summary>
/// 官方内建模板索引中的单个模板清单条目。
/// </summary>
internal sealed record BuiltinTemplateIndexItem
{
    public required string TemplateId { get; init; }

    public required string File { get; init; }

    public required string Sha256 { get; init; }
}

/// <summary>
/// 存储在 <c>expedition-blueprints</c> 域中的内部包装记录，额外保存最近一次落地该蓝图的 <see cref="LastAppliedProposalId"/> 以支持崩溃后幂等重试。
/// </summary>
internal sealed record ExpeditionStoredBlueprintRecord
{
    public required string Id { get; init; }

    public ExpeditionBlueprintStatus Status { get; init; }

    public long Revision { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public required ExpeditionBlueprintDocument Document { get; init; }

    public string? TemplateId { get; init; }

    public string? TemplateSha256 { get; init; }

    public IReadOnlyList<ExpeditionBlueprintRevisionSnapshot> History { get; init; } = [];

    public string? LastAppliedProposalId { get; init; }

    public ExpeditionBlueprintRecord ToPublicRecord() => new()
    {
        Id = Id,
        Status = Status,
        Revision = Revision,
        UpdatedAt = UpdatedAt,
        Document = Document,
        TemplateId = TemplateId,
        TemplateSha256 = TemplateSha256,
        History = History,
    };

    public static ExpeditionStoredBlueprintRecord FromPublicRecord(
        ExpeditionBlueprintRecord record,
        string? lastAppliedProposalId = null) => new()
        {
            Id = record.Id,
            Status = record.Status,
            Revision = record.Revision,
            UpdatedAt = record.UpdatedAt,
            Document = record.Document,
            TemplateId = record.TemplateId,
            TemplateSha256 = record.TemplateSha256,
            History = record.History,
            LastAppliedProposalId = lastAppliedProposalId,
        };
}
