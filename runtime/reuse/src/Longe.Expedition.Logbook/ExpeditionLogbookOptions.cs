namespace Longe.Expedition.Logbook;

/// <summary>
/// 远征日志账本与营地存储的配置选项。
/// </summary>
public sealed record ExpeditionLogbookOptions
{
    /// <summary>所有远征域绑定的持久化后端名称（默认 <c>main</c>）。</summary>
    public string Backend { get; init; } = "main";

    /// <summary>按月明细的滚动保留月数（默认 24 个自然月）。</summary>
    public int RetentionMonths { get; init; } = 24;

    /// <summary>月报查询未指定月数时返回的默认自然月数（最大 36）。</summary>
    public int DefaultMonthsWindow { get; init; } = 12;

    /// <summary>单次冷回填批量处理的会话数上限（默认 16）。</summary>
    public int MaxSessionsPerBatch { get; init; } = 16;

    /// <summary>单次回填读取单会话事件的单页上限（默认 128）。</summary>
    public int MaxEventsPerPage { get; init; } = 128;

    /// <summary>分页查询列表时缺省单页条数。</summary>
    public int DefaultQueryLimit { get; init; } = 50;

    /// <summary>单会话在限流窗口内允许提交施工建议的最大次数（默认 3）。</summary>
    public int MaxProposalRatePerWindow { get; init; } = 3;

    /// <summary>施工建议提交频率限流窗口（默认 60 秒）。</summary>
    public TimeSpan ProposalRateWindow { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>已拒绝施工申请卡的保留期限（默认 30 天）。</summary>
    public TimeSpan RejectedProposalRetention { get; init; } = TimeSpan.FromDays(30);

    /// <summary>官方内建蓝图模板清单所在目录；为空时自动定位 <c>blueprints/builtin</c>。</summary>
    public string? BuiltinTemplatesDirectory { get; init; }

    /// <summary>显式覆盖新写入会话的默认分桶时区 ID；为空时使用本机时区的规范 IANA 标识。</summary>
    public string? DefaultBucketTimeZone { get; init; }

    /// <summary>插件激活时是否注册 <c>expedition_blueprint_submit</c> 工具（默认开启）。</summary>
    public bool EnableSubmitTool { get; init; } = true;

    /// <summary>宿主就绪后是否自动执行有界初始冷回填（默认开启）。</summary>
    public bool AutoBackfillOnReady { get; init; } = true;

    /// <summary>用于确定性时间判断与测试注入的时钟提供者。</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
