using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Core;

namespace Longe.DurableTasks;

/// <summary>一次会话耐久准入的结算状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DurableAdmissionStatus>))]
public enum DurableAdmissionStatus
{
    /// <summary>已落入会话权威日志并获得 durable ack；任务可以据此推进。</summary>
    [JsonStringEnumMemberName("admitted")]
    Admitted,

    /// <summary>该 admissionKey 对应的投递已被会话消费（去重命中既存事实）。</summary>
    [JsonStringEnumMemberName("consumed")]
    Consumed,

    /// <summary>
    /// 准入在被持久化前被取消；同 key 不得原地重试——重新入队必须换
    /// admissionKey（旧 key 已结算为取消，不承诺再次可写）。
    /// </summary>
    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    /// <summary>
    /// 未获 durable 确认而被进程内隔离（#664）：副作用结局未知——
    /// 调用方不得据此自动重放；durable 日志重启复核后才恢复可判定态。
    /// </summary>
    [JsonStringEnumMemberName("isolated")]
    Isolated,
}

/// <summary>
/// 会话耐久准入的回执：同一 authority+会话+admissionKey 的重复投递返回同一回执。
/// 仅证明目标会话内的本地事实——fork/复制出的新会话不继承旧会话的去重。
/// </summary>
/// <param name="DeliveryId">本次准入结算的投递标识。</param>
/// <param name="SessionId">投递落入的会话。</param>
/// <param name="Status">admitted / consumed / cancelled / isolated。</param>
/// <param name="AdmissionKey">结算的准入凭证（回传，便于审计对账）。</param>
/// <param name="PayloadHash">payload 的规范化哈希；同 key 不同 hash 的冲突在提交期已被拒绝。</param>
public sealed record DurableAdmissionReceipt(
    string DeliveryId,
    SessionId SessionId,
    DurableAdmissionStatus Status,
    string AdmissionKey,
    string PayloadHash);

/// <summary>
/// 面向会话的可靠消息准入通道（#648）：由 P1 提供底层实现，
/// P2/P3/#592 统一接入，不各自发明 inbox 持久化。
/// </summary>
/// <remarks>
/// 合同（见站点「durable task」规范页的投递一节）：
/// 同一个业务 delivery 的键与 payload 关联随 inbox 准入事实落入同一会话权威日志，
/// 并在 durable ack 后才推进任务记录——确定会话 id 或 pending inbox id
/// 都不等于消息历史去重。会话被别的宿主持有时等待，不夺锁、不另建同名会话。
/// 同 admissionKey 但 payload 不同抛 <see cref="DurableTaskConflictException"/>（<c>task/conflict</c>）；
/// 未获持久化确认抛 <see cref="DurableTaskException"/>（<c>task/admission-failed</c>）。
/// </remarks>
public interface ISessionDurableAdmission
{
    /// <summary>
    /// 将一个业务投递准入门指定会话的 inbox，直到写入权威日志并确认。
    /// <paramref name="admissionKey"/> 是幂等凭证：同一 authority+会话+key 的重复投递
    /// 返回同一 <see cref="DurableAdmissionReceipt"/>，不产生第二条消息；
    /// 已结算为 <see cref="DurableAdmissionStatus.Cancelled"/> 的 key 不可原地重新入队，
    /// 须换 key 发起新一次投递。
    /// </summary>
    /// <param name="sessionId">目标会话。持锁冲突时等待，不夺锁。</param>
    /// <param name="admissionKey">准入凭证（如 <c>{kind}:{deliveryId}</c>）。</param>
    /// <param name="payload">投递载荷（任意 JSON，快照边界同 <see cref="DurableTaskRecord.Input"/>）。</param>
    /// <param name="sourceKind">可选的 durable producer 归属 kind（默认 <c>durable-task</c>）；如 SDK run 用 <c>sdk-run</c>。</param>
    /// <param name="source">可信生产者指定的来源元数据；不参与准入键、载荷哈希或授权判定。</param>
    /// <param name="provenance">可选结构化 provenance（如 <see cref="InboxMessageProvenance.Webhook"/>），
    /// 原样传进构造的 <see cref="InboxMessage"/>；不参与准入键、载荷哈希或授权判定。
    /// 与 <paramref name="source"/> 的 source kind 组合必须满足 <see cref="InboxMessage"/>
    /// 的 provenance 校验（webhook source 必须带 webhook provenance）。</param>
    ValueTask<DurableAdmissionReceipt> AdmitAsync(
        SessionId sessionId,
        string admissionKey,
        JsonElement payload,
        CancellationToken cancellation = default,
        string? sourceKind = null,
        InboxMessageSource? source = null,
        InboxMessageProvenance? provenance = null);

    /// <summary>
    /// 只读结算查询（#664）：按同一 authority+会话+admissionKey 的命名空间查
    /// durable 准入的投影态。不落盘、不投递、不制造消息——ACK 丢失后的收据
    /// 物化走这里，重新投递仍是 <see cref="AdmitAsync"/> 的职责。
    /// 会话被别的宿主持有时同样等待（<paramref name="cancellation"/> 有界）。
    /// </summary>
    /// <param name="sessionId">目标会话；未存活时按同一冷启动路径恢复。</param>
    /// <param name="admissionKey">与投递时相同的准入凭证。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>
    /// 投影中的结算记录（含 <see cref="DurableAdmissionStatus.Isolated"/> 的
    /// 结局未知态）；该会话日志中没有此 key 的准入事实时为 <see langword="null"/>。
    /// </returns>
    ValueTask<DurableAdmissionReceipt?> GetAdmissionAsync(
        SessionId sessionId,
        string admissionKey,
        CancellationToken cancellation = default);
}
