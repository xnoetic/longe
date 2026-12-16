using System.Text.Json;

namespace Longe.DurableTasks;

/// <summary><see cref="IDurableTasks.CreateAsync"/> 的创建参数。</summary>
public sealed record DurableTaskCreateOptions
{
    /// <summary>任务类别标识；必须已有登记定义。</summary>
    public required string Kind { get; init; }

    /// <summary>
    /// 不可变初始输入载荷：任意 JSON 值的快照。提交时实现方负责 Clone/校验为
    /// detached <see cref="JsonElement"/>；调用方不得指望传入后对源数据的改动被跟踪。
    /// requestId 幂等比较其规范化哈希。
    /// </summary>
    public required JsonElement Input { get; init; }

    /// <summary>
    /// 可选幂等键。命名空间 = <see cref="DurableTaskRecord.Authority"/> +
    /// <see cref="Producer"/>：同键比较 <see cref="DurableTaskRecord.Kind"/>、
    /// <see cref="DurableTaskRecord.Owner"/> 与规范化 input 哈希——
    /// 两个来源不会让同一 key 互相去重。在留存窗口内同 requestId 且相同
    /// kind+input 返回已有记录；同 requestId 但载荷冲突抛
    /// <see cref="DurableTaskConflictException"/>；tombstone 窗口过期清理后不再承诺幂等拦截。
    /// </summary>
    public string? RequestId { get; init; }

    /// <summary>
    /// 生产者标识，必填：参与 requestId 命名空间（authority + producer），
    /// 使两个来源不会相互去重或复用权限。
    /// </summary>
    public required string Producer { get; init; }

    /// <summary>所有者：宿主级缺席、会话任务为会话 ID、子任务为父任务 ID。</summary>
    public string? Owner { get; init; }

    /// <summary>
    /// 父任务 ID：父子可重入协议要求父任务先把子任务 intent 与派生 child task ID
    /// 原子写进自身检查点，再幂等物化；重启时重复创建同 ID 的调用返回既有记录。
    /// </summary>
    public string? ParentId { get; init; }

    /// <summary>
    /// 预派生的任务 ID（父子协议用）：父任务已在自身检查点内记录了该 ID。
    /// 非父子场景的随机创建不声明本字段，由存储分配。
    /// </summary>
    public string? TaskId { get; init; }

    /// <summary>是否后台任务（父级取消/join 级联的边界）。</summary>
    public bool Background { get; init; }
}

/// <summary><see cref="IDurableTasks.ListAsync"/> 的过滤条件；全部可选，且逐项 AND 收窄。</summary>
public sealed record DurableTaskFilter
{
    /// <summary>按任务类别收窄。</summary>
    public string? Kind { get; init; }

    /// <summary>按所有者收窄；<see langword="null"/> 不按所有者过滤。</summary>
    public string? Owner { get; init; }

    /// <summary>按父任务收窄（列出某任务的子树）。</summary>
    public string? ParentId { get; init; }

    /// <summary>按顶级状态收窄。</summary>
    public DurableTaskStateKind? State { get; init; }

    /// <summary>按 requestId 收窄。</summary>
    public string? RequestId { get; init; }
}

/// <summary>终态视图（<see cref="IDurableTasks.OutcomesAsync"/> 的单行）。</summary>
public sealed record DurableTaskOutcomeView
{
    /// <summary>任务 ID。</summary>
    public required string Id { get; init; }

    /// <summary>任务类别。</summary>
    public required string Kind { get; init; }

    /// <summary>结算结果；终态记录必有值。</summary>
    public required DurableTaskOutcome Outcome { get; init; }

    /// <summary>结算时刻（UTC）。</summary>
    public required DateTimeOffset CompletedAt { get; init; }

    /// <summary>终态输出载荷（detached 快照，定义产出）。</summary>
    public JsonElement? Output { get; init; }

    /// <summary>结算时记录的 Revision。</summary>
    public required long Revision { get; init; }
}

/// <summary>
/// durable task 服务门面（#648）：创建/取消/查询/等待/终态枚举。
/// 全部读取返回当时的 <see cref="DurableTaskRecord.Revision"/>/<see cref="DurableTaskRecord.Etag"/>,
/// 供调用方做后续 CAS。
/// </summary>
public interface IDurableTasks
{
    /// <summary>当前生产者的不可变、非秘密身份 descriptor；不签发 grant，也不替代服务授权。
    /// 不支持此能力的第三方 provider 必须显式失败，消费者不得猜测 authority。</summary>
    DurableTaskAuthority CurrentAuthority => throw new NotSupportedException("The durable task provider does not expose its current authority.");

    /// <summary>
    /// 本宿主是否持有主调度租约（jobs-durable 等消费者据此前置拒绝
    /// reject-before-sideeffect：passive 宿主不得创建会产生副作用的任务）。
    /// 不支持此能力的 provider 显式失败，消费者按不可用来处理。
    /// </summary>
    bool IsPrimary => throw new NotSupportedException("The durable task provider does not expose scheduler primacy.");

    /// <summary>
    /// 创建任务。<see cref="DurableTaskCreateOptions.RequestId"/> 幂等去重：
    /// 同 requestId 同 kind+input 返回既有记录（含已终态记录），
    /// 载荷冲突抛 <see cref="DurableTaskConflictException"/>。
    /// </summary>
    ValueTask<DurableTaskRecord> CreateAsync(
        DurableTaskCreateOptions options,
        CancellationToken cancellation = default);

    /// <summary>
    /// 请求取消任务：置位 <see cref="DurableTaskRecord.AbortRequested"/>。
    /// 已持久化终态不能被迟到取消复活；AbortRequested 与结算的竞争以 CAS 顺序裁决。
    /// 直接取消 Background 边界任务仍生效。
    /// </summary>
    /// <exception cref="KeyNotFoundException">任务记录不存在（从未创建，或终态任务超过留存窗口已被回收）。</exception>
    ValueTask AbortAsync(string id, string? reason = null, CancellationToken cancellation = default);

    /// <summary>读取任务视图与当前 Etag/Revision；不存在返回 <see langword="null"/>。</summary>
    ValueTask<DurableTaskRecord?> GetAsync(string id, CancellationToken cancellation = default);

    /// <summary>按 kind、owner、状态等过滤任务。</summary>
    ValueTask<IReadOnlyList<DurableTaskRecord>> ListAsync(
        DurableTaskFilter filter,
        CancellationToken cancellation = default);

    /// <summary>
    /// 等待任务进入终态或超时。超时返回当时的记录（非终态）；
    /// 调用方取消传播 <paramref name="cancellation"/>。
    /// </summary>
    ValueTask<DurableTaskRecord> WaitAsync(
        string id,
        TimeSpan timeout,
        CancellationToken cancellation = default);

    /// <summary>查询终态结果；行项与 requestId tombstone 的保留窗口分别定义。</summary>
    ValueTask<IReadOnlyList<DurableTaskOutcomeView>> OutcomesAsync(
        DurableTaskFilter filter,
        CancellationToken cancellation = default);
}
