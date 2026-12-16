using System.Text.RegularExpressions;

namespace Longe.Llm;

/// <summary>
/// 上游 <c>attributionHeaders()</c>（dsh ddefc45f）的共享实现：所有第一方
/// LLM 出站请求携带同一 user-agent；DeepSeek chat/messages 主请求与 Files
/// 辅助 API 不得各自再拼一份。
/// </summary>
public static partial class LlmAttribution
{
    /// <summary>
    /// 追加在 user-agent 末尾的 RFC 9110 product token 来源（dsh #8225 <c>DSH_USER_AGENT_SUFFIX</c> 的对应物）；
    /// 宿主按 profile 启动时由 <c>Longe.Boot.UserAgentProfile</c> 设为 <c>longe-profile/&lt;profile&gt;</c>。
    /// </summary>
    public const string SuffixVariable = "LONGE_USER_AGENT_SUFFIX";

    private static readonly string Base =
        $"longe/{typeof(LlmAttribution).Assembly.GetName().Version} (+https://github.com/xnoetic/longe)";

    /// <summary>当前 user-agent：基础 product token，加上 <see cref="SuffixVariable"/> 给出的后缀。</summary>
    /// <exception cref="InvalidOperationException">后缀不是 RFC 9110 product token。</exception>
    public static string UserAgent => Compose(Environment.GetEnvironmentVariable(SuffixVariable));

    /// <summary>拼出 user-agent；空后缀即基础值。</summary>
    /// <param name="suffix">RFC 9110 product token，例如 <c>longe-profile/web</c>。</param>
    /// <exception cref="InvalidOperationException">后缀不是 RFC 9110 product token。</exception>
    public static string Compose(string? suffix)
    {
        if (string.IsNullOrEmpty(suffix)) return Base;
        if (!Product().IsMatch(suffix))
        {
            throw new InvalidOperationException(
                $"{SuffixVariable} must be an RFC 9110 product token; got \"{suffix}\"");
        }

        return $"{Base} {suffix}";
    }

    [GeneratedRegex(@"^[!#$%&'*+.^_`|~0-9A-Za-z-]+(?:/[!#$%&'*+.^_`|~0-9A-Za-z-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Product();
}
