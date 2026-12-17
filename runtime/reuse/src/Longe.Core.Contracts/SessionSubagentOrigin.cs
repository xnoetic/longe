using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>子 Session 的不可变 durable 来源；与当前进程里的 Agent owner generation 无关。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SessionSubagentOrigin
{
    private static readonly Utf16JsonCodec<SessionSubagentOrigin> Codec = Utf16Json.CreateCodec<SessionSubagentOrigin>(new JsonSerializerOptions
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, RespectRequiredConstructorParameters = true });

    /// <summary>从 parent identity、生命周期模式与谱系深度构造完整来源。</summary>
    public SessionSubagentOrigin(string parentSessionId, bool continuable, int depth)
    {
        ArgumentException.ThrowIfNullOrEmpty(parentSessionId);
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        ParentSessionId = parentSessionId;
        Continuable = continuable;
        Depth = depth;
    }

    /// <summary>创建它的 durable parent Session identity。</summary>
    public string ParentSessionId { get; }
    /// <summary>是否允许经 parent-addressed continuation 再次激活。</summary>
    public bool Continuable { get; }
    /// <summary>从 root 起的谱系深度。</summary>
    public int Depth { get; }

    /// <summary>提供物理 provider 共用的无损 UTF-16 JSON 表示。</summary>
    public string ToJson() => Codec.Serialize(this).GetRawText();

    /// <summary>读取并验证物理 provider 保存的完整来源。</summary>
    public static SessionSubagentOrigin ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Codec.Deserialize(document.RootElement) ?? throw new JsonException("subagent origin is null");
    }
}
