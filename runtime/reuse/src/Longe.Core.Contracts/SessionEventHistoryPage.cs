namespace Longe.Core;

/// <summary>会话历史读取的连续页与固定尾界。</summary>
/// <param name="Events">本页按绝对 seq 排序的事件。</param>
/// <param name="NextOffset">下一页应读取的包含边界。</param>
/// <param name="UpperBound">此次分页遍历稳定的排他尾界。</param>
public sealed record SessionEventHistoryPage(
    IReadOnlyList<SessionEvent> Events,
    SessionLogOffset NextOffset,
    SessionLogOffset UpperBound);

/// <summary>为 exact live Session 提供权威异步历史页的读取器。</summary>
public interface ISessionEventHistoryReader
{
    /// <summary>读取 exact Session 的一页历史；不得替换其 header 或生命周期身份。</summary>
    ValueTask<SessionEventHistoryPage> ReadAsync(
        ISession session,
        SessionLogOffset from,
        int count,
        SessionLogOffset? upperBound,
        CancellationToken cancellation = default);
}

/// <summary>允许 coordinator 为 exact live Session 绑定历史读取器并推进持久化水位。</summary>
public interface ISessionEventHistoryOwner
{
    /// <summary>获取当前仍保留原始事件引用的首个绝对位置。</summary>
    SessionLogOffset RetainedBaseOffset { get; }

    /// <summary>绑定当前生命周期的唯一权威读取器；传入 null 时解除绑定。</summary>
    void BindHistoryReader(ISessionEventHistoryReader? reader);

    /// <summary>仅当当前读取器与指定实例相同时解除绑定。</summary>
    /// <param name="reader">要解除的 exact coordinator reader。</param>
    /// <returns>当前绑定已由指定读取器拥有并被解除时返回 true。</returns>
    bool UnbindHistoryReader(ISessionEventHistoryReader reader);

    /// <summary>释放已成功持久化的 raw event 前缀。</summary>
    void ReleaseDurablePrefix(SessionLogOffset nextOffset);

    /// <summary>获取从绝对水位开始的当前 retained undurable suffix。</summary>
    IReadOnlyList<SessionEvent> CaptureRetainedRange(SessionLogOffset from, SessionLogOffset toExclusive);
}
