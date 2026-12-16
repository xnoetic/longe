namespace Longe.Core;

/// <summary>
/// 可选的 live-session durable commit 屏障（#1019）。
/// </summary>
/// <remarks>
/// 默认没有提供者：append 只在内存提交后返回，durable 化由 write-behind 在后台推进。
/// 提供者出现时，每次 append 在**释放 append gate 之后**被 await 一次，让调用方（producer）
/// 的推进绑定到真实 durable 边界——例如评测故障注入需要在目标事件的 durable cut 上
/// 让 producer 同步失败，而不是事后才发现断点。屏障抛出即让本次 append 失败。
/// 生产组合不提供该服务，因此生产时序零变化。
/// </remarks>
public interface ISessionCommitBarrier
{
    /// <summary>事件已提交到 live session 后调用；实现可等待其 durable 化。</summary>
    /// <param name="session">提交该事件的 exact live session。</param>
    /// <param name="sessionEvent">刚提交的事件。</param>
    /// <param name="cancellation">append 调用的取消令牌。</param>
    ValueTask OnCommittedAsync(
        ISession session,
        SessionEvent sessionEvent,
        CancellationToken cancellation = default);
}
