namespace Longe.Core.Session;

/// <summary>Session provider 的 profile 配置。</summary>
public sealed class SessionConfig
{
    /// <summary>根 Session 是否将 header minting 保留给组合中的 persistence authority。</summary>
    public bool DeferHeaderFinalization { get; set; }
}
