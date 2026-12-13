using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace Cordis.Loader;

/// <summary>
/// 统一组合、catalog 与设置写入的配置绑定语义：大小写不敏感的 YAML 属性绑定，
/// 支持 volatile 引用与 JSON 子树；不使用 System.Text.Json 的类型反射缓存。
/// </summary>
public static class ConfigBinder
{
    /// <summary>
    /// 仅宿主类型共享进程级反射管道；可回收类型每次新建管道，避免实例缓存钉住 ALC。
    /// </summary>
    private static readonly IDeserializer SharedDeserializer = CreateDeserializer();

    /// <summary>
    /// 将 JSON 值按组合行的规则绑定成指定类型；JSON null 返回 null。
    /// JSON 先转为宿主侧 YAML 节点，字符串先解码再转义，数字保留原始文本。
    /// 本方法只绑定，不执行默认实例构造、volatile 缺省补齐或 DataAnnotations 校验。
    /// </summary>
    /// <remarks>
    /// 属性使用 CLR 名称或 YamlMember 别名，不采用 JsonPropertyName / JsonConverter；
    /// 标量转换及未知属性拒绝规则与 YAML 组合一致，与程序集是否可回收无关。
    /// </remarks>
    public static object? Bind(JsonElement config, Type configType)
    {
        ArgumentNullException.ThrowIfNull(configType);
        using var writer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        new YamlStream(new YamlDocument(ToYaml(config))).Save(writer, assignAnchors: false);
        return BindYaml(writer.ToString(), configType);
    }

    internal static object? BindYaml(string yaml, Type configType)
        => (configType.IsCollectible ? CreateDeserializer() : SharedDeserializer)
            .Deserialize(yaml, configType);

    private static IDeserializer CreateDeserializer()
        => new DeserializerBuilder()
            .WithCaseInsensitivePropertyMatching()
            .WithTypeConverter(new VolatileConfigYamlTypeConverter())
            .WithTypeConverter(new JsonElementYamlTypeConverter())
            .Build();

    private static YamlNode ToYaml(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => new YamlMappingNode(element.EnumerateObject().Select(property =>
            new KeyValuePair<YamlNode, YamlNode>(String(property.Name), ToYaml(property.Value)))),
        JsonValueKind.Array => new YamlSequenceNode(element.EnumerateArray().Select(ToYaml)),
        JsonValueKind.String => String(element.GetString()!),
        JsonValueKind.Number => new YamlScalarNode(element.GetRawText()) { Style = ScalarStyle.Plain },
        JsonValueKind.True => new YamlScalarNode("true") { Style = ScalarStyle.Plain },
        JsonValueKind.False => new YamlScalarNode("false") { Style = ScalarStyle.Plain },
        JsonValueKind.Null => new YamlScalarNode("null") { Style = ScalarStyle.Plain },
        _ => throw new ArgumentException("Undefined JSON cannot be bound as config.", nameof(element)),
    };

    private static YamlScalarNode String(string value) => new(value) { Style = ScalarStyle.DoubleQuoted };
}
