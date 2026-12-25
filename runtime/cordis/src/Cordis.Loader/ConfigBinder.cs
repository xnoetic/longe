using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace Cordis.Loader;

/// <summary>
/// 统一组合、catalog 与设置写入的配置绑定语义：优先使用编译期源生成的
/// <see cref="IConfigAdapter"/>（零反射、无 <c>DeserializerBuilder</c>），JIT 场景下
/// 对未注册的动态/可回收类型回退到反射路径。
/// </summary>
public static class ConfigBinder
{
    /// <summary>
    /// 仅宿主类型共享进程级反射管道；可回收类型每次新建管道，避免实例缓存钉住 ALC。
    /// </summary>
    private static readonly Lazy<IDeserializer> SharedDeserializer = new(CreateDeserializer);

    /// <summary>
    /// 将 JSON 值按组合行的规则绑定成指定类型；JSON null 返回 null。
    /// 本方法只绑定，不执行默认实例构造、volatile 缺省补齐或 DataAnnotations 校验。
    /// </summary>
    /// <remarks>
    /// 属性使用 CLR 名称或 YamlMember 别名，不采用 JsonPropertyName / JsonConverter；
    /// 标量转换及未知属性拒绝规则与 YAML 组合一致，与程序集是否可回收无关。
    /// </remarks>
    public static object? Bind(JsonElement config, Type configType)
    {
        ArgumentNullException.ThrowIfNull(configType);
        if (ConfigAdapterRegistry.TryGet(configType, out var adapter))
            return adapter.BindJson(config);
        if (!LoaderRuntimeSwitches.EnableReflectionConfig)
            throw new NotSupportedException(
                $"No compile-time generated config adapter registered for '{configType.FullName}'. Annotate it with [CordisConfig] or attach Cordis.Loader.Generator.");
        return BindJsonByReflection(config, configType);
    }

    internal static object? BindYaml(string yaml, Type configType)
    {
        if (ConfigAdapterRegistry.TryGet(configType, out var adapter))
            return adapter.BindYaml(yaml);
        if (!LoaderRuntimeSwitches.EnableReflectionConfig)
            throw new NotSupportedException(
                $"No compile-time generated config adapter registered for '{configType.FullName}'. Annotate it with [CordisConfig] or attach Cordis.Loader.Generator.");
        return BindYamlByReflection(yaml, configType);
    }

    internal static object CreateDefault(Type configType)
    {
        if (ConfigAdapterRegistry.TryGet(configType, out var adapter))
            return adapter.CreateDefault();
        if (!LoaderRuntimeSwitches.EnableReflectionConfig)
            throw new NotSupportedException(
                $"No compile-time generated config adapter registered for '{configType.FullName}'.");
        return CreateDefaultByReflection(configType);
    }

    [RequiresUnreferencedCode("Dynamic config creation requires reflection when no generated adapter exists.")]
    private static object CreateDefaultByReflection(Type configType)
        => Activator.CreateInstance(configType)!;

    [RequiresUnreferencedCode("Dynamic config binding requires reflection when no generated adapter exists.")]
    [RequiresDynamicCode("YamlDotNet DeserializerBuilder requires dynamic code.")]
    private static object? BindJsonByReflection(JsonElement config, Type configType)
    {
        using var writer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        new YamlStream(new YamlDocument(ToYaml(config))).Save(writer, assignAnchors: false);
        return BindYamlByReflection(writer.ToString(), configType);
    }

    [RequiresUnreferencedCode("Dynamic YAML binding requires reflection when no generated adapter exists.")]
    [RequiresDynamicCode("YamlDotNet DeserializerBuilder requires dynamic code.")]
    private static object? BindYamlByReflection(string yaml, Type configType)
        => (configType.IsCollectible ? CreateDeserializer() : SharedDeserializer.Value)
            .Deserialize(yaml, configType);

    [RequiresUnreferencedCode("YamlDotNet DeserializerBuilder requires unreferenced code.")]
    [RequiresDynamicCode("YamlDotNet DeserializerBuilder requires dynamic code.")]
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
