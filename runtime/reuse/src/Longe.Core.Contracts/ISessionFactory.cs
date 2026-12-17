namespace Longe.Core;

/// <summary>Creates unpublished in-memory sessions for programmatic Agent factory use.</summary>
public interface ISessionFactory
{
    /// <summary>Creates one unpublished session with an optional restored identity, seed log, and header.</summary>
    /// <param name="id">Optional restored session identity. A new version 7 UUID is minted when omitted.</param>
    /// <param name="seed">Optional complete event-log seed beginning at sequence zero.</param>
    /// <param name="inheritedEventCount">
    /// Optional explicit fork-inherited prefix length of <paramref name="seed"/>. Required whenever a
    /// non-empty seed is supplied without <paramref name="header"/>（禁止隐式 seed-count 回退）；
    /// forbidden when an authoritative header is supplied, because the header owns the boundary.
    /// </param>
    /// <param name="header">Optional exact durable header to reuse verbatim for a prepared or resumed lifecycle.</param>
    /// <param name="deferHeaderFinalization">
    /// Whether an owning publication transaction will install the authoritative header before visibility.
    /// </param>
    /// <param name="requestedCwd">
    /// Optional per-session working directory requested at creation; the header mint authority
    /// consumes it at finalization（dsh session.create 的 cwd 参数）。
    /// </param>
    /// <param name="requestedSubagentOrigin">由 parent owner 提供、在 header mint 前固定的子代理来源。</param>
    /// <returns>A live session that has not been published as the process-wide <see cref="ISession"/>.</returns>
    ISession Create(
        SessionId? id = null,
        IEnumerable<SessionEvent>? seed = null,
        SessionLogOffset? inheritedEventCount = null,
        SessionHeader? header = null,
        bool deferHeaderFinalization = false,
        string? requestedCwd = null,
        SessionSubagentOrigin? requestedSubagentOrigin = null);
}
