using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>本次恢复边界的 payload；原始 header 的 seed identity 保持不变。</summary>
public sealed record EndSeedEventData
{
    /// <summary>创建 end-seed payload。</summary>
    /// <param name="inherited">
    /// 只为 <see langword="true"/> 的可选标签：标记本日志的 seed 前缀自身继承自 fork
    /// parent（fork 构造写入；live append 永远缺席）。
    /// </param>
    public EndSeedEventData(bool? inherited = null)
    {
        if (inherited is false)
        {
            throw new ArgumentOutOfRangeException(
                nameof(inherited),
                "The end-seed 'inherited' tag is only written as true.");
        }

        Inherited = inherited;
    }

    /// <summary>Gets whether this log's seed prefix is fork-inherited.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Inherited { get; }
}
