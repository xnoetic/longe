using System.Text.Json;
using Longe.Core;

namespace Longe.DurableTasks;

/// <summary>
/// 一条任务记录绑定的不可变执行 authority（#648）：创建时固化、此后不随宿主配置漂移。
/// requestId 的命名空间 = 本 authority + 生产者；同一 requestId 在两个 authority
/// 下互不解释、互不去重。
/// </summary>
/// <param name="Home">实际 home 目录（<c>LONGE_HOME</c> 解析结果）的规范化表示。</param>
/// <param name="Profile">profile 标识（独立于 composition 的维）。</param>
/// <param name="Composition">composition 标识（独立于 profile 的维）。</param>
/// <param name="Cwd">创建时的 per-session 工作目录（或组合级缺省）。</param>
/// <param name="IdentityRef">非秘密身份引用（如用户/主体标识的稳定摘要）；不含任何凭证材料。</param>
public sealed record DurableTaskAuthority(
    string Home,
    string Profile,
    string Composition,
    string? Cwd = null,
    string? IdentityRef = null);

/// <summary>
/// 声明当前哪一代宿主执行认领此任务。重启/重认领时 generation 递增；
/// 旧世代提交的写入一律以 <c>task/conflict</c> 拒绝（claim fence）。
/// </summary>
/// <param name="Generation">单调递增的认领世代号。</param>
/// <param name="Claimant">认领者标识（宿主实例 ID 等），仅供诊断。</param>
public sealed record DurableTaskClaim(long Generation, string? Claimant = null);

/// <summary>
/// 阶段检查点：<c>phase</c> 判别字段 + 任意 JSON 负载（durable program counter）。
/// </summary>
/// <remarks>
/// <paramref name="Body"/> 为 detached <see cref="JsonElement"/>：提交与读取时实现方负责
/// <see cref="JsonElement.Clone"/>，调用方此后对自己持有的源数据做任何改动都不影响
/// 已存/已读副本；调用方则不得跨提交复用自己 mutate 过的 <see cref="JsonNode"/> 再传入。
/// 该元素可表达对象、数组、标量与 <see langword="null"/>。
/// </remarks>
public sealed record DurableTaskCheckpoint(string Phase, JsonElement? Body = null);

/// <summary>持久化的 durable task 记录（#648）。创建者与存储后端共同成形；全部字段只读投影。</summary>
public sealed record DurableTaskRecord
{
    /// <summary>任务唯一标识。</summary>
    public required string Id { get; init; }

    /// <summary>任务类别标识（如 <c>longe.jobs.durable</c>、<c>longe.webhook.delivery</c>、<c>routines.run</c>）。</summary>
    public required string Kind { get; init; }

    /// <summary>任务记录数据结构本身的 schema 版本（物理格式演进用，与定义版本无关）。</summary>
    public required int RecordVersion { get; init; }

    /// <summary>对应任务定义的版本号，与代码逻辑版本对应；选取/迁移依据见规范文档。</summary>
    public required int DefinitionVersion { get; init; }

    /// <summary>
    /// 单调递增的逻辑修改版本号：每次已提交变更递增，防止内容散列相同的
    /// ABA 现象；CAS 裁决之一。
    /// </summary>
    public required long Revision { get; init; }

    /// <summary>存储后端分配的不透明并发校验标识；每次提交后由后端重发。</summary>
    public required string Etag { get; init; }

    /// <summary>
    /// 所有者标识：宿主级任务为 <see langword="null"/>；会话任务为会话 ID；
    /// 子任务为父任务 ID（以父级身份解析）。
    /// </summary>
    public string? Owner { get; init; }

    /// <summary>
    /// 父任务 ID（<see cref="Owner"/> 为父任务 ID 时的结构化面）；无父任务缺席。
    /// 父子可重入协议的登记凭据写在父任务检查点里，本字段是解析后的指针。
    /// </summary>
    public string? ParentId { get; init; }

    /// <summary>是否后台任务：父级默认取消/join 级联的边界；直接取消该任务仍生效。</summary>
    public bool Background { get; init; }

    /// <summary>是否已收到取消请求；与结算竞争以 CAS 顺序裁决。</summary>
    public bool AbortRequested { get; init; }

    /// <summary>
    /// 取消原因；用户取消与宿主/插件停止是不同原因——
    /// 停止仅撤销本代调度，不把持久任务永久取消。未请求时缺席。
    /// </summary>
    public string? AbortReason { get; init; }

    /// <summary>
    /// 不可变初始输入载荷：任意 JSON 值的 detached <see cref="JsonElement"/> 快照，
    /// 创建提交时由实现方 Clone/校验，此后读出/写入都是边界拷贝。
    /// requestId 幂等比较其规范化哈希。
    /// </summary>
    public required JsonElement Input { get; init; }

    /// <summary>顶级状态（含 waiting/completing/terminal 参数见 <see cref="Wait"/>/<see cref="Outcome"/>）。</summary>
    public required DurableTaskStateKind State { get; init; }

    /// <summary><see cref="DurableTaskStateKind.Waiting"/> 时的等待参数；其余状态缺席。</summary>
    public DurableTaskWait? Wait { get; init; }

    /// <summary>
    /// 终态结果：<see cref="DurableTaskStateKind.Completing"/> 时为暂留 outcome，
    /// <see cref="DurableTaskStateKind.Terminal"/> 时必有值；其余状态缺席。
    /// </summary>
    public DurableTaskOutcome? Outcome { get; init; }

    /// <summary>
    /// 结算输出载荷（detached <see cref="JsonElement"/> 快照，由 <see cref="DurableTaskStepResult.Done"/>/
    /// <see cref="DurableTaskStepResult.Completing"/> 携带；缺席表示无输出）。
    /// </summary>
    public JsonElement? Output { get; init; }

    /// <summary>当前阶段检查点；任务重启续跑的直接依据。</summary>
    public required DurableTaskCheckpoint Checkpoint { get; init; }

    /// <summary>
    /// 先写者胜键值表：步骤去重与幂等标识。值是任意 JSON 的 detached
    /// <see cref="JsonElement"/>（含对象/数组）；键冲突返回已存值，返回前保证 durable。
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement>? Memos { get; init; }

    /// <summary>绑定的不可变执行 authority。</summary>
    public required DurableTaskAuthority Authority { get; init; }

    /// <summary>当前 claim 世代；无活跃认领时缺席。</summary>
    public DurableTaskClaim? Claim { get; init; }

    /// <summary>创建时刻（UTC）。</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>最近一次已提交变更时刻（UTC）。</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>创建时的 <c>requestId</c> 幂等键；未声明缺席。tombstone 窗口内持续保留。</summary>
    public string? RequestId { get; init; }

    /// <summary>
    /// 任务的持久化阻塞/暂缓原因（如缺代码 <c>task/missing-definition</c>、
    /// <c>task/too-new</c>、<c>task/migration-failed</c>）；非终态的派生展示，无阻塞时缺席。
    /// </summary>
    public string? HoldReason { get; init; }

    /// <summary>
    /// requestId tombstone 留存截止时刻（UTC）：进入终态时按留存窗口（默认 7 天）
    /// 计算写入；逾期后记录可彻底删除，不再对旧 key 承诺去重。
    /// 仍被父任务等待或有未确认通知引用的记录不得清理，此时本字段不构成删除许可。
    /// </summary>
    public DateTimeOffset? RetainedUntil { get; init; }
}
