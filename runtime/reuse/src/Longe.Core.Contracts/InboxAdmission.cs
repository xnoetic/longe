using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>
/// durable 准入凭证（#652）：随消息写入同一条 <c>agent/inbox/spliced</c> 事件——
/// admissionKey、payload 哈希与目标消息构成单个原子记录。同 key + 同 payloadHash
/// 的重复投递幂等返回同一回执，同 key 不同 hash 拒绝提交；inbox 投影据此维护
/// admitted → consumed / cancelled 的结算轨迹。
/// </summary>
public sealed record InboxAdmission
{
    /// <summary>创建准入凭证。</summary>
    /// <param name="key">准入凭证键（如 <c>{kind}:{deliveryId}</c>）；在同一会话日志内唯一。</param>
    /// <param name="payloadHash">payload 的规范化哈希；同 key 不同 hash 即冲突。</param>
    public InboxAdmission(string key, string payloadHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadHash);
        Key = key;
        PayloadHash = payloadHash;
    }

    /// <summary>准入凭证键。</summary>
    public string Key { get; }

    /// <summary>payload 的规范化哈希。</summary>
    public string PayloadHash { get; }
}

/// <summary>一条准入记录在 inbox 投影中的结算状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<InboxAdmissionStatus>))]
public enum InboxAdmissionStatus
{
    /// <summary>已落入 durable 日志且仍在 pending 队列中（投影中的 admitted）。</summary>
    [JsonStringEnumMemberName("pending")]
    Pending,

    /// <summary>投递已被会话消费（claim 或无取消语义的 splice 移除）。</summary>
    [JsonStringEnumMemberName("consumed")]
    Consumed,

    /// <summary>投递在消费前被取消；同 key 不可原地重新入队，须换 key。</summary>
    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    /// <summary>
    /// 未获 durable 确认而被本进程隔离：不再可被 claim，同 key 的后续准入被拒绝。
    /// 仅存活于进程内投影——重启后由 durable 日志重新裁定该 key 的真实状态。
    /// </summary>
    [JsonStringEnumMemberName("isolated")]
    Isolated,
}

/// <summary>
/// 准入凭证冲突（#664）：同 admissionKey 以不同 payloadHash 重新投递，或写入撞到
/// 已在 durable 日志中结算的同 key 记录。durable 准入的投影态契约失败形状，
/// 与 inbox 其他 <see cref="InvalidOperationException"/> 用法区分。
/// </summary>
public sealed class InboxAdmissionConflictException : InvalidOperationException
{
    /// <summary>创建冲突异常。</summary>
    /// <param name="message">失败描述。</param>
    public InboxAdmissionConflictException(string message)
        : base(message)
    {
    }
}

/// <summary>inbox 投影中的一条准入记录（去重检查的结算视图）。</summary>
/// <param name="Key">准入凭证键。</param>
/// <param name="MessageId">承载该准入的 inbox 消息 identity（即 delivery id）。</param>
/// <param name="PayloadHash">写入时记录的 payload 哈希。</param>
/// <param name="Status">当前结算状态。</param>
public sealed record InboxAdmissionRecord(
    string Key,
    string MessageId,
    string PayloadHash,
    InboxAdmissionStatus Status);

/// <summary><see cref="IInbox.AdmitAsync"/> 的返回值。</summary>
/// <param name="Record">本次准入命中的投影记录（新写入或既有记录的原样回执）。</param>
/// <param name="Created">
/// <see langword="true"/> = 本次调用实际写入并确认了新投递；
/// <see langword="false"/> = 去重命中既有记录（未产生第二条消息）。
/// </param>
public sealed record InboxAdmissionResult(InboxAdmissionRecord Record, bool Created);
