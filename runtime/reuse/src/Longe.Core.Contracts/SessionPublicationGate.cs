namespace Longe.Core;

/// <summary>
/// Session 写入相对发布生命周期所处的阶段（dsh SessionEntry.announcement 与 store 成员关系的
/// Longe 投影）。只有 <see cref="Independent"/> 与 <see cref="Writable"/> 允许追加。
/// </summary>
public enum SessionPublicationState
{
    /// <summary>从未进入发布事务的独立 Session：可写（fork/restore 构造器、发布前准备）。</summary>
    Independent = 0,

    /// <summary>已进入发布事务、尚未开始 <c>session/created</c> 派发：只读。</summary>
    Entered = 1,

    /// <summary><c>session/created</c> 正在派发：只读，创建监听器不得写入。</summary>
    Announcing = 2,

    /// <summary><c>session/created</c> 派发成功完成：可写。</summary>
    Writable = 3,

    /// <summary><c>session/created</c> 派发失败：只读且本次进入不可重试宣告。</summary>
    AnnouncementFailed = 4,

    /// <summary>已退出发布（移除/退役）：只读，直到新的发布事务再次进入。</summary>
    Retired = 5,
}

/// <summary>
/// Agent 工厂驱动的 Session 发布门（dsh #6619 store-owned Session 写入时序）：进入发布后，
/// Session 在 <c>session/created</c> 同步派发完成之前与退出之后拒绝追加；从未进入发布的
/// 独立 Session 保持可写。实现必须让状态迁移与追加准入线性化。
/// </summary>
public interface ISessionPublicationGate
{
    /// <summary>当前发布阶段。</summary>
    SessionPublicationState PublicationState { get; }

    /// <summary>
    /// 进入一次发布事务：<see cref="SessionPublicationState.Independent"/> 或
    /// <see cref="SessionPublicationState.Retired"/> 迁移到 <see cref="SessionPublicationState.Entered"/>。
    /// </summary>
    /// <exception cref="InvalidOperationException">Session 已处于另一次进行中的发布。</exception>
    void EnterPublication();

    /// <summary>开始 <c>session/created</c> 派发：只允许从 <see cref="SessionPublicationState.Entered"/> 迁移。</summary>
    /// <exception cref="InvalidOperationException">未进入发布，或本次进入已经宣告过。</exception>
    void BeginAnnouncement();

    /// <summary>
    /// 结束 <c>session/created</c> 派发：成功迁移到 <see cref="SessionPublicationState.Writable"/>，
    /// 失败迁移到 <see cref="SessionPublicationState.AnnouncementFailed"/>（不可重试）。
    /// 若派发期间已退出发布则保持 <see cref="SessionPublicationState.Retired"/>。
    /// </summary>
    /// <param name="succeeded">全部创建监听器是否成功返回。</param>
    void CompleteAnnouncement(bool succeeded);

    /// <summary>退出发布：任何已进入状态迁移到 <see cref="SessionPublicationState.Retired"/>；重复调用幂等。</summary>
    void RetirePublication();
}

/// <summary>
/// Session 在发布生命周期之外被追加时抛出的领域错误：进入发布后、<c>session/created</c>
/// 完成前，宣告失败后，或退出发布后。被拒绝的追加不改变日志。
/// </summary>
public sealed class SessionWriteRejectedException : InvalidOperationException
{
    /// <summary>创建异常。</summary>
    /// <param name="sessionId">被拒绝写入的 Session。</param>
    /// <param name="state">拒绝时的发布阶段。</param>
    public SessionWriteRejectedException(SessionId sessionId, SessionPublicationState state)
        : base(state is SessionPublicationState.Retired
            ? $"session \"{sessionId}\" cannot append after it left publication"
            : $"session \"{sessionId}\" cannot append before session/created completes")
    {
        SessionId = sessionId;
        State = state;
    }

    /// <summary>被拒绝写入的 Session。</summary>
    public SessionId SessionId { get; }

    /// <summary>拒绝时的发布阶段。</summary>
    public SessionPublicationState State { get; }
}
