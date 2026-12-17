namespace Longe.Core;

/// <summary>Current SessionEvent vocabulary version stored in <see cref="SessionHeader.Version"/>.</summary>
public static class SessionFormat
{
    /// <summary>
    /// Longe session event format —— 自有版本线，与 dsh 的 V3 无对应关系，单调递增。
    /// 变更分类（规则见 AGENTS.md「会话持久化纪律」，same-version 登记见
    /// site/pages/persistence.md）：
    /// same-version（不 bump）= 新增可选 event-body 属性、required→optional、
    /// 新增普通事件类型（默认 required-on-read）；version-bump = optional→required、
    /// 新增 required 属性、payload 类型变更、删除或重命名事件、任何 header/envelope
    /// 结构变化。每次词汇结构差异都必须登记，即便 same-version。
    /// 14 = system prompt 迁为 <c>system/message</c> surface 节点、<c>request/header</c> 去 system 化
    /// （dsh V3 等价语义；无 released 前代数据迁移链）。
    /// 15 = <c>turn/end</c> 新增 <c>forked</c> reason、<c>user/message</c> 与
    /// <c>agent/inbox/spliced.inserted[]</c> 的 <c>sourceKind</c> 字符串改为 producer-owned
    /// <c>source</c> 对象（<c>kind</c> discriminator + 随 <c>form</c> 的必填字段，未知 kind
    /// 与额外字段逐字节保留）、<c>session/end-seed</c> 新增可选 <c>inherited</c> 标签、
    /// <c>session/title-llm-request.messages[]</c> 新增 required <c>source</c>
    /// （对齐 dsh V4 source admission）。
    /// 17 = N04 全仓改名：<c>tool/result</c> 富内容判别前缀与标题来源标记换成 Longe 自有取值。
    /// 18 = surfaceOp replace 端点的合法取值拓宽（#1247）：端点只是「当前 surface 上首个/末个
    /// 被遮蔽节点」的身份，位置顺序由 fold 独占校验，数值上 <c>end &lt; start</c> 完全合法
    /// （第一次 replace 把更新的事件插到旧位置之后，surface 就不再 seq 递增）。v17 读者会把这种
    /// 合法日志在 <c>ParseOptionalSurface</c> 处当作损坏拒绝，属「拓宽既有字段的合法域」的
    /// version-bump；按 pre-release 规则 v17 日志同样整体拒读，不做兼容层。
    /// </summary>
    public const int Version = 18;
}

/// <summary>
/// Immutable out-of-log session identity shared by live sessions, persistence, and derived projections.
/// Distinct from provider schema versions and application ids.
/// </summary>
public sealed class SessionHeader
{
    /// <summary>Creates one complete immutable session header.</summary>
    public SessionHeader(
        SessionId id,
        long createdAt,
        int version = SessionFormat.Version,
        string? cwd = null,
        string? composition = null,
        string? profile = null,
        string? preset = null,
        SessionLogOffset? inheritedEventCount = null,
        SessionSubagentOrigin? subagentOrigin = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(createdAt);
        if (inheritedEventCount is { } inherited)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(inherited.Value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(inherited.Value, 9_007_199_254_740_991);
        }

        if (id == default)
        {
            throw new ArgumentException("A session header requires a non-default session id.", nameof(id));
        }

        Id = id;
        CreatedAt = createdAt;
        Version = version;
        Cwd = cwd;
        Composition = composition;
        Profile = profile;
        Preset = preset;
        InheritedEventCount = inheritedEventCount;
        if (subagentOrigin?.ParentSessionId == id.Value) throw new ArgumentException("a subagent cannot own itself", nameof(subagentOrigin));
        SubagentOrigin = subagentOrigin;
    }

    /// <summary>Gets the session event-format version.</summary>
    public int Version { get; }

    /// <summary>Gets the session identity.</summary>
    public SessionId Id { get; }

    /// <summary>Gets the Unix-ms creation time.</summary>
    public long CreatedAt { get; }

    /// <summary>Gets the workspace cwd, when recorded.</summary>
    public string? Cwd { get; }

    /// <summary>Gets the composition identity, when recorded.</summary>
    public string? Composition { get; }

    /// <summary>Gets the profile identity, when recorded.</summary>
    public string? Profile { get; }

    /// <summary>
    /// Gets the initial agent preset identity of this session, in
    /// <c>&lt;preset-id&gt;@&lt;content-hash&gt;</c> form, when one was selected before the
    /// header was minted. Blank-session switches never rewrite this field; the
    /// authoritative current identity is the ordered <c>agent-preset/selected</c>
    /// event fold with this value as the baseline.
    /// </summary>
    public string? Preset { get; }

    /// <summary>
    /// Gets the exact number of fork-inherited leading events, or
    /// <see langword="null"/> when this lifecycle has no recorded fork boundary. When
    /// present it is an exact cut that never exceeds the session log length; physical
    /// stores keep encoding it under the legacy <c>seedLength</c> field name.
    /// </summary>
    public SessionLogOffset? InheritedEventCount { get; }

    /// <summary>不可变子代理来源；缺席才是独立 Session，fork seed 不自动继承来源。</summary>
    public SessionSubagentOrigin? SubagentOrigin { get; }

    /// <summary>
    /// Tests whether another header carries the same complete immutable session identity.
    /// </summary>
    /// <param name="other">The candidate header, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> only when every immutable field is equal.</returns>
    public bool HasSameIdentity(SessionHeader? other)
        => other is not null
            && Version == other.Version
            && Id == other.Id
            && CreatedAt == other.CreatedAt
            && string.Equals(Cwd, other.Cwd, StringComparison.Ordinal)
            && string.Equals(Composition, other.Composition, StringComparison.Ordinal)
            && string.Equals(Profile, other.Profile, StringComparison.Ordinal)
            && string.Equals(Preset, other.Preset, StringComparison.Ordinal)
            && InheritedEventCount == other.InheritedEventCount
            && SubagentOrigin == other.SubagentOrigin;
}
