using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Expedition.Definitions;

/// <summary>只读哨兵数据源配方（仅三选一形态，禁止包含明文凭据）。</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Command), "command")]
[JsonDerivedType(typeof(McpTool), "mcpTool")]
[JsonDerivedType(typeof(HttpJson), "httpJson")]
public abstract record SensorRecipe
{
    /// <summary>在 ReadOnly 沙箱策略内执行的受控只读命令行配方。</summary>
    /// <param name="Executable">可执行程序名或路径。</param>
    /// <param name="Args">固定参数列表。</param>
    /// <param name="WorkingDirectory">只读工作目录；缺省使用宿主安全根。</param>
    /// <param name="TimeoutSeconds">单次执行超时秒数。</param>
    public sealed record Command(
        string Executable,
        IReadOnlyList<string> Args,
        string? WorkingDirectory,
        int TimeoutSeconds) : SensorRecipe;

    /// <summary>只读 MCP 工具调用配方（沿用宿主 MCP 连接与 Credentials grant，禁止写凭据进配方）。</summary>
    /// <param name="Server">MCP 服务器标识。</param>
    /// <param name="Tool">只读工具名。</param>
    /// <param name="Arguments">固定 JSON 参数对象。</param>
    public sealed record McpTool(
        string Server,
        string Tool,
        JsonElement Arguments) : SensorRecipe;

    /// <summary>只读 HTTP JSON 拉取配方（默认只允许 GET/HEAD，禁止跨 host 重定向，响应上限 256 KiB）。</summary>
    /// <param name="Url">目标 http/https 地址。</param>
    /// <param name="Method">HTTP 方法，缺省为 GET。</param>
    /// <param name="Headers">非敏感静态请求头（禁止 authorization 等秘钥头）。</param>
    public sealed record HttpJson(
        Uri Url,
        string? Method,
        IReadOnlyDictionary<string, string>? Headers) : SensorRecipe
    {
        /// <summary>可选关联的 <c>Longe.Credentials</c> 凭据 grant ID（运行时按需解析，配方不存明文）。</summary>
        public string? GrantId { get; init; }

        /// <summary>对于非 GET/HEAD 方法的显式二次确认标记；未确认时默认拒绝执行。</summary>
        public bool WriteConfirmed { get; init; }
    }
}

/// <summary>看板受限组件白名单（仅 5 种合法形态）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SensorFieldComponent>))]
public enum SensorFieldComponent
{
    /// <summary>单值数字（必须携带 source 与 readAt）。</summary>
    [JsonStringEnumMemberName("number")]
    Number,

    /// <summary>纯文本条目列表（最多 20 条）。</summary>
    [JsonStringEnumMemberName("list")]
    List,

    /// <summary>同单位对比柱条（最多 8 条）。</summary>
    [JsonStringEnumMemberName("bars")]
    Bars,

    /// <summary>无坐标轴与环比的紧凑折线（6..60 点）。</summary>
    [JsonStringEnumMemberName("sparkline")]
    Sparkline,

    /// <summary>http/https 外部安全跳转按钮。</summary>
    [JsonStringEnumMemberName("link")]
    Link,
}

/// <summary>把哨兵 JSON 响应字段映射到受限看板组件的声明。</summary>
public sealed record SensorFieldMapping
{
    /// <summary>映射目标键名。</summary>
    public required string Key { get; init; }

    /// <summary>JSON 提取路径（例如 <c>$.status</c>）。</summary>
    public required string JsonPath { get; init; }

    /// <summary>展示组件类型。</summary>
    public SensorFieldComponent Component { get; init; } = SensorFieldComponent.Number;

    /// <summary>字段显示标签。</summary>
    public string? Label { get; init; }

    /// <summary>数值单位（可选）。</summary>
    public string? Unit { get; init; }

    /// <summary>渲染顺序索引。</summary>
    public int Order { get; init; }
}

/// <summary>哨兵配置配方记录，存储在 <c>expedition-sensor-recipes</c>（AuthoritativeRecords）。</summary>
public sealed record SensorRecipeRecord
{
    /// <summary>配方唯一 ID。</summary>
    public required string Id { get; init; }

    /// <summary>关联的营地建筑蓝图 ID（可选，也可先于蓝图在经典项目看板使用）。</summary>
    public string? BlueprintId { get; init; }

    /// <summary>配方展示标题。</summary>
    public required string Title { get; init; }

    /// <summary>三选一只读执行配方。</summary>
    public required SensorRecipe Recipe { get; init; }

    /// <summary>字段映射清单。</summary>
    public IReadOnlyList<SensorFieldMapping> Fields { get; init; } = [];

    /// <summary>读数过期阈值（分钟，超过降旗显示上次读数时间）。</summary>
    public int StaleAfterMinutes { get; init; } = 60;

    /// <summary>轮询间隔（分钟，最小 1 分钟即 60 秒，默认 15 分钟，上限 1440）。</summary>
    public int IntervalMinutes { get; init; } = 15;

    /// <summary>是否启用周期性 durable-task 执行。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>是否已在经典侧由玩家确认只读命令/请求边界。</summary>
    public bool ReadOnlyConfirmed { get; init; }

    /// <summary>若由第三方扩展预设实例化，记录源预设 ID，卸载后可诚实降级为未知来源。</summary>
    public string? PresetId { get; init; }

    /// <summary>CAS 修订号。</summary>
    public long Revision { get; init; }

    /// <summary>单次调度代的随机令牌，用于区分同 ID 重建后的 durable-task 请求与过期回调。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScheduleToken { get; init; }
}

/// <summary>单次哨兵执行结果类别。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SensorExecutionStatus>))]
public enum SensorExecutionStatus
{
    /// <summary>执行成功并产出新读数。</summary>
    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    /// <summary>执行失败（携带原错误码与错误摘要前 200 字）。</summary>
    [JsonStringEnumMemberName("failed")]
    Failed,

    /// <summary>因上一次执行未结束而跳过本轮触发。</summary>
    [JsonStringEnumMemberName("skipped-overlap")]
    SkippedOverlap,
}

/// <summary>前端与经典看板消费的诚实三态读数状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SensorReadingState>))]
public enum SensorReadingState
{
    /// <summary>在过期阈值内的有效读数。</summary>
    [JsonStringEnumMemberName("fresh")]
    Fresh,

    /// <summary>超出过期阈值的历史成功读数。</summary>
    [JsonStringEnumMemberName("stale")]
    Stale,

    /// <summary>最近一次尝试失败（不抹除也不归零上一次成功读数）。</summary>
    [JsonStringEnumMemberName("disconnected")]
    Disconnected,
}

/// <summary>单条不可变哨兵执行读数记录。</summary>
/// <param name="RecipeId">来源配方 ID。</param>
/// <param name="ReadAt">本次采集尝试时间（UTC）。</param>
/// <param name="TookMs">本次采集耗时毫秒数。</param>
/// <param name="Status">执行结果状态。</param>
/// <param name="Values">提取的纯 JSON 值表（成功时非空，失败/跳过时为空）。</param>
/// <param name="ErrorCode">失败时的原始错误码。</param>
/// <param name="ErrorText">失败时的原始错误摘要（截断不超过 200 字）。</param>
public sealed record SensorReadingRecord(
    string RecipeId,
    DateTimeOffset ReadAt,
    long TookMs,
    SensorExecutionStatus Status,
    IReadOnlyDictionary<string, JsonElement>? Values = null,
    string? ErrorCode = null,
    string? ErrorText = null);

/// <summary>单个哨兵当前三态完整快照。</summary>
/// <param name="Recipe">当前配方配置。</param>
/// <param name="LastSuccess">最近一次成功读数（永不被后续失败清除）。</param>
/// <param name="LastAttempt">最近一次尝试记录（含失败或重叠跳过）。</param>
/// <param name="EffectiveState">经评估的新鲜/过期/断线状态。</param>
/// <param name="SourceAvailable">若由外部包预设衍生，指示其源包当前是否仍已装载。</param>
public sealed record SensorSnapshot(
    SensorRecipeRecord Recipe,
    SensorReadingRecord? LastSuccess,
    SensorReadingRecord? LastAttempt,
    SensorReadingState EffectiveState,
    bool SourceAvailable = true);
