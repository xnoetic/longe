namespace Longe.Llm;

/// <summary>
/// provider-neutral reasoning-effort 名称与模型目录词表（off/low/medium/high/max）之间的
/// 单一规范化入口。目录、设置页与 wire 序列化都以规范名表达；请求组装前的解析与
/// subagent route 校验共用本表，不允许各处再建同义词表。
/// </summary>
public static class ReasoningEffortNames
{
    /// <summary>
    /// 把一个 effort 名称规范化为目录词表形式。接受 <c>none</c> 与
    /// <c>xhigh</c>/<c>extrahigh</c>/<c>extra-high</c>/<c>extra_high</c> 等别名
    /// （<c>xhigh</c> 是 roster 契约允许、目录词表按 <c>max</c> 执行的档位）；无法识别返回
    /// <see langword="null"/>，由调用方决定 fail-closed。
    /// </summary>
    /// <param name="value">模型面或持久化记录中的 effort 名称。</param>
    /// <returns>规范目录名；未知名称返回 <see langword="null"/>。</returns>
    public static string? Canonicalize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Trim().ToLowerInvariant() switch
        {
            "off" or "none" => "off",
            "low" => "low",
            "medium" => "medium",
            "high" => "high",
            "xhigh" or "extrahigh" or "extra-high" or "extra_high" or "max" => "max",
            _ => null,
        };
    }
}
