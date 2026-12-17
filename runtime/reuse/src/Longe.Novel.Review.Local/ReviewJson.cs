using System.Text.Json;

namespace Longe.Novel.Review.Local;

/// <summary>review 域共享 JSON 选项（camelCase；与 provider 记录形状一致）。</summary>
internal static class BatchJson2
{
    /// <summary>序列化选项。</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>序列化。</summary>
    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>反序列化（非法 JSON 返回 null，由调用方按 corrupt 处理）。</summary>
    public static T? FromJson<T>(string json)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
