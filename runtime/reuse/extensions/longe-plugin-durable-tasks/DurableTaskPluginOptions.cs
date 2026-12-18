namespace LongePlugins.DurableTasks;

/// <summary>
/// durable task 运行时配置（plugin-package-v1 config row）。
/// authority 维（home/profile/composition/cwd/identityRef）在创建任务时固化进记录，
/// 此后不随宿主配置漂移——调度认领与开机对账都以记录上的 authority 为准。
/// </summary>
public sealed class DurableTaskPluginOptions
{
    /// <summary>承载任务记录的 named storage backend（如 <c>main</c>）；缺省为 <c>main</c>。</summary>
    public required string Backend { get; set; } = "main";

    /// <summary>
    /// 实际 home 目录，必须由宿主显式传入绝对路径，没有缺省（#122）。未设置、只有空白或不是绝对路径时
    /// 插件拒绝启动，不回退到 <c>LONGE_HOME</c> 或 <c>~/.longe</c>，也不展开环境变量。
    /// <c>tasks/scheduler.lock</c> 与 authority.Home 都以它的规范绝对路径为准。
    /// </summary>
    public string? Home { get; set; }

    /// <summary>authority 的 profile 维（缺省 <c>local</c>）。</summary>
    public string Profile { get; set; } = "local";

    /// <summary>authority 的 composition 维；只取本选项，未设置时记为 <c>unknown</c>。</summary>
    public string? Composition { get; set; }

    /// <summary>authority 的工作目录维（组合级缺省 cwd）。</summary>
    public string? Cwd { get; set; }

    /// <summary>authority 的非秘密身份引用（稳定摘要，不含凭证材料）。</summary>
    public string? IdentityRef { get; set; }

    /// <summary>调度器内核锁与运行目录；缺省 <c>{home}/tasks</c>，设置时必须是绝对路径，否则拒绝启动（#122）。</summary>
    public string? TasksDirectory { get; set; }

    /// <summary>认领者标识（诊断用）；缺省 <c>pid-{pid}-{guid}</c>。</summary>
    public string? Claimant { get; set; }

    /// <summary>主调度循环的介质轮询周期（毫秒，默认 750）。</summary>
    public int PollIntervalMs { get; set; } = 750;

    /// <summary>被动宿主重试获取主控锁的周期（毫秒，默认 2000）。</summary>
    public int LeaseRetryMs { get; set; } = 2_000;

    /// <summary>卸载时的协作排空窗口（毫秒，默认 15000）；超时后保留锁句柄并上报。</summary>
    public int DrainTimeoutMs { get; set; } = 15_000;

    /// <summary>requestId tombstone 幂等留存窗口（天，默认 7）。</summary>
    public int TombstoneDays { get; set; } = 7;

    /// <summary>终态任务 outcome 记录的留存窗口（天，默认 30；与 tombstone 窗口分别定义）。</summary>
    public int OutcomeRetentionDays { get; set; } = 30;

    /// <summary>
    /// 是否复用任务记录/tombstone 的解码结果（默认开启）：每次仍权威读取，原文、etag、version 未变才复用，
    /// 不改变可见性语义；关闭时每次都解码。
    /// </summary>
    public bool RecordCache { get; set; } = true;

    /// <summary>
    /// 兼容旧配置：缓存已不再按 TTL 复用，正值被忽略；0 仍表示关闭缓存（等同 <see cref="RecordCache"/> = false）。
    /// </summary>
    public int RecordCacheTtlMs { get; set; } = 30_000;

    /// <summary>被动模式下每次锁竞争失败后的阻塞诊断上报间隔（轮数，默认 30 ≈ 每分钟）。</summary>
    public int PassiveReportEveryRounds { get; set; } = 30;
}
