namespace Longe.Llm;

/// <summary>
/// Provider-neutral 的推理 token 注入面（上游 <c>resolveToken(origin)</c> 的
/// DEVIATE 形状）。实现只对它声称拥有的
/// 精确 inference origin 解析凭据：origin 必须精确匹配（scheme + host + port），
/// 带 userinfo 的地址一律拒绝，且不跟随 redirect——重定向后的地址不再是本
/// source 声明的那个 origin。
/// </summary>
public interface IInferenceTokenSource
{
    /// <summary>解析一个 inference endpoint 的注入凭据。</summary>
    /// <param name="origin">绝对 endpoint origin。</param>
    /// <returns>凭据值；origin 不属于本 source（或带 userinfo）时 <see langword="null"/>。</returns>
    ValueTask<string?> ResolveTokenAsync(Uri origin);
}

/// <summary>
/// 不持有任何凭据的缺省 <see cref="IInferenceTokenSource"/>：对任何 origin
/// 一律返回 <see langword="null"/>。
/// </summary>
public sealed class NullInferenceTokenSource : IInferenceTokenSource
{
    private NullInferenceTokenSource()
    {
    }

    /// <summary>共享单例。</summary>
    public static NullInferenceTokenSource Instance { get; } = new();

    /// <inheritdoc />
    public ValueTask<string?> ResolveTokenAsync(Uri origin)
        => ValueTask.FromResult<string?>(null);
}
