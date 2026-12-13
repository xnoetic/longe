namespace Longe.LocalStorage;

/// <summary>描述原子发布前置期望被违反的种类。</summary>
public enum AtomicFileExpectationKind
{
    /// <summary>target 应当缺失，但发布前已出现竞态 entry。</summary>
    Missing,

    /// <summary>target 应当保持为调用方验证过的 entry，但发布前已变化。</summary>
    Existing,
}

/// <summary>
/// 表示原子发布的前置期望在 publication 线性化点之前被竞态打破；
/// 竞态 winner 的 entry、内容与权限保持原样，未被 staging 覆盖。
/// </summary>
public sealed class AtomicFileExpectationException : IOException
{
    internal AtomicFileExpectationException(
        AtomicFileExpectationKind expectation,
        string message,
        Exception? inner = null)
        : base(message, inner)
    {
        Expectation = expectation;
    }

    /// <summary>获取被违反的前置期望种类。</summary>
    public AtomicFileExpectationKind Expectation { get; }
}
