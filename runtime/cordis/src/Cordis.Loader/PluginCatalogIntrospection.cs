using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.Json.Schema;

namespace Cordis.Loader;

/// <summary>catalog 条目的展示元数据（工作台目录用）；全部可选。</summary>
/// <param name="DisplayName">显示名。</param>
/// <param name="Description">一行描述。</param>
/// <param name="Group">分组（会话 / 工具 / LLM / Web / 扩展…）。</param>
public sealed record PluginCatalogMetadata(
    string? DisplayName = null,
    string? Description = null,
    string? Group = null);

/// <summary>一条 catalog 条目的公开描述（不含工厂，不暴露跨 ALC 的 <see cref="Type"/>）。</summary>
/// <param name="Name">插件 name。</param>
/// <param name="Source">来源（内建 / 外部包）。</param>
/// <param name="Metadata">登记的展示元数据；未登记为 null。</param>
/// <param name="HasConfig">条目是否声明 config 类型（决定配置面可用性）。</param>
/// <param name="Assembly">提供程序集名（发行包身份）；未声明为 null。</param>
public sealed record PluginCatalogEntryInfo(
    string Name,
    PluginCatalogSource Source,
    PluginCatalogMetadata? Metadata,
    bool HasConfig,
    string? Assembly = null);

/// <summary>一条 config 校验问题；<see cref="Path"/> 为属性名或嵌套路径（未知为空串）。</summary>
public sealed record PluginConfigIssue(string Path, string Message);

/// <summary>
/// <see cref="PluginCatalog"/> 的内省扩展：展示元数据登记、JSON Schema 导出（映射
/// DataAnnotations）与「与组合加载同一路径」的 config 校验。给插件工作台等管理面消费；
/// 不改变既有注册/装载语义。
/// </summary>
public static class PluginCatalogIntrospection
{
    /// <summary>解析可独立构建的真实插件入口；宿主闭包或不受支持的构造形态返回 null。</summary>
    public static (string Type, string? ConfigType)? DescribeCopyEntryPoint(this PluginCatalog catalog, string name)
    {
        if (!LoaderRuntimeSwitches.EnableReflectionConfig) return null;
        return DescribeCopyEntryPointByReflection(catalog, name);
    }

    [RequiresUnreferencedCode("Copy entry point introspection uses reflection.")]
    private static (string Type, string? ConfigType)? DescribeCopyEntryPointByReflection(PluginCatalog catalog, string name)
    {
        if (!catalog.TryDescribe(name, out var info) || info.Assembly is null) return null;
        var configType = catalog.ConfigTypeOf(name);
        Type pluginType;
        try
        {
            pluginType = catalog.Create(name, null).GetType();
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // 不编造必填配置来实例化宿主工厂；缺少可用默认值或构造失败时明确归为不可复制。
            return null;
        }

        string assemblyName;
        try
        {
            assemblyName = PluginPackageIdentity.FromAssembly(pluginType.Assembly).Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        if (!pluginType.IsVisible || pluginType.IsAbstract || pluginType.FullName is null
            || assemblyName != info.Assembly) return null;
        var compatible = configType is null
            ? pluginType.GetConstructor(Type.EmptyTypes) is not null
            : (typeof(IConfigurablePlugin).IsAssignableFrom(pluginType)
                && pluginType.GetConstructor(Type.EmptyTypes) is not null)
              || pluginType.GetConstructors().Any(ctor => ctor.GetParameters() is [{ } parameter]
                  && parameter.ParameterType.IsAssignableFrom(configType));
        return compatible ? (pluginType.FullName, configType?.FullName) : null;
    }

    /// <summary>为一个已注册条目登记展示元数据；未注册的 name 是注册期错误。</summary>
    public static void RegisterMetadata(this PluginCatalog catalog, string name, PluginCatalogMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(metadata);
        lock (catalog._metadataGate)
        {
            if (!catalog.Contains(name))
            {
                throw new ArgumentException(
                    $"Cannot register metadata for unknown plugin '{name}'; register the plugin first.",
                    nameof(name));
            }

            catalog._metadata[name] = metadata;
        }
    }

    /// <summary>描述一个条目；未注册返回 false（info 为占位值）。</summary>
    public static bool TryDescribe(this PluginCatalog catalog, string name, out PluginCatalogEntryInfo info)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrEmpty(name);
        PluginCatalogMetadata? metadata;
        lock (catalog._metadataGate)
        {
            metadata = catalog._metadata.TryGetValue(name, out var registered) ? registered : null;
        }

        var (source, hasConfig, assembly) = catalog.DescribeEntry(name);
        info = new PluginCatalogEntryInfo(name, source ?? PluginCatalogSource.Builtin, metadata, hasConfig, assembly);
        return source is not null;
    }

    /// <summary>
    /// 从条目的 config 类型导出 JSON Schema 并映射 DataAnnotations：Required / Display /
    /// DefaultValue，以及与组合加载投影共用的校验约束（见 <see cref="ConfigSchemaConstraints"/>）。
    /// 无 config 类型的条目返回 <see langword="null"/>。只做当次反射，不建立跨 ALC 缓存。
    /// </summary>
    public static JsonNode? ExportConfigSchema(this PluginCatalog catalog, string name)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var configType = catalog.ConfigTypeOf(name);
        if (configType is null)
        {
            return null;
        }

        if (ConfigAdapterRegistry.TryGet(configType, out var adapter))
            return adapter.ExportSchema();
        if (!LoaderRuntimeSwitches.EnableReflectionConfig)
            throw new NotSupportedException($"No generated config adapter registered for '{configType.FullName}'.");
        return ExportConfigSchemaByReflection(configType);
    }

    [RequiresUnreferencedCode("Dynamic config schema export uses reflection.")]
    [RequiresDynamicCode("Dynamic config schema export uses JSON reflection.")]
    private static JsonNode? ExportConfigSchemaByReflection(Type configType)
    {
        var schema = configType.Assembly.IsCollectible
            ? ReflectSchema(configType, new Dictionary<Type, string>(), "#")
            : new JsonSerializerOptions
            {
                TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
            }.GetJsonSchemaAsNode(configType);
        Enrich(configType, schema.AsObject());
        return schema;
    }

    // 外部包的 schema 与 defaults 一样不能经过 STJ 的进程级反射缓存。
    [RequiresUnreferencedCode("Dynamic schema reflection inspects arbitrary config types.")]
    private static JsonObject ReflectSchema(Type type, Dictionary<Type, string> active, string path)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        if (underlying is not null)
        {
            var schema = ReflectSchema(underlying, active, path);
            if (schema["type"] is JsonValue value)
                schema["type"] = new JsonArray(value.GetValue<string>(), "null");
            return schema;
        }
        if (type == typeof(bool)) return new JsonObject { ["type"] = "boolean" };
        if (type == typeof(string) || type == typeof(char) || type == typeof(Guid)
            || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan))
            return new JsonObject { ["type"] = "string" };
        if (type.IsEnum || type.IsPrimitive || type == typeof(decimal))
            return new JsonObject { ["type"] = type == typeof(float) || type == typeof(double) || type == typeof(decimal) ? "number" : "integer" };
        if (active.TryGetValue(type, out var reference)) return new JsonObject { ["$ref"] = reference };
        active[type] = path;
        try
        {
            var dictionary = type.GetInterfaces().Append(type).FirstOrDefault(candidate => candidate.IsGenericType
                && candidate.GetGenericTypeDefinition() == typeof(IDictionary<,>));
            if (dictionary is not null)
                return new JsonObject { ["type"] = "object", ["additionalProperties"] = ReflectSchema(dictionary.GetGenericArguments()[1], active, path + "/additionalProperties") };
            var sequence = type.GetInterfaces().Append(type).FirstOrDefault(candidate => candidate.IsGenericType
                && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            if (sequence is not null)
                return new JsonObject { ["type"] = "array", ["items"] = ReflectSchema(sequence.GetGenericArguments()[0], active, path + "/items") };
            var properties = new JsonObject();
            foreach (var property in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                if (property.CanRead && property.GetIndexParameters().Length == 0)
                    properties[property.Name] = ReflectSchema(property.PropertyType, active,
                        path + "/properties/" + property.Name.Replace("~", "~0").Replace("/", "~1"));
            return new JsonObject { ["type"] = "object", ["properties"] = properties };
        }
        finally { active.Remove(type); }
    }

    /// <summary>
    /// 条目 config 类型的默认实例（无参构造）JSON 投影；无 config 类型或无法构造为
    /// <see langword="null"/>。只做当次反射，不建立跨 ALC 缓存。
    /// </summary>
    public static JsonNode? ExportConfigDefaults(this PluginCatalog catalog, string name)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var configType = catalog.ConfigTypeOf(name);
        if (configType is null)
        {
            return null;
        }

        if (ConfigAdapterRegistry.TryGet(configType, out var adapter))
            return adapter.ExportDefaults();
        if (!LoaderRuntimeSwitches.EnableReflectionConfig)
            throw new NotSupportedException($"No generated config adapter registered for '{configType.FullName}'.");
        return ExportConfigDefaultsByReflection(configType);
    }

    [RequiresUnreferencedCode("Dynamic config defaults export uses reflection.")]
    [RequiresDynamicCode("Dynamic config defaults export uses JSON reflection.")]
    private static JsonNode? ExportConfigDefaultsByReflection(Type configType)
    {
        try
        {
            var instance = Activator.CreateInstance(configType);
            return instance is null
                ? null
                : configType.Assembly.IsCollectible ? ProjectDefaults(instance, new HashSet<object>(ReferenceEqualityComparer.Instance))
                : JsonNode.Parse(JsonSerializer.Serialize(instance, configType, new JsonSerializerOptions
                {
                    TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
                }));
        }
        catch (Exception error) when (error is MissingMethodException or InvalidOperationException)
        {
            return null;
        }
    }

    // STJ 的反射元数据缓存仍可能保留 collectible Type；此路径只把值投影成宿主 JSON 节点。
    [RequiresUnreferencedCode("Dynamic default projection uses reflection.")]
    [RequiresDynamicCode("Dynamic default projection uses JSON reflection.")]
    private static JsonNode? ProjectDefaults(object? value, HashSet<object> visiting)
    {
        if (value is null) return null;
        var type = value.GetType();
        if (type.IsEnum) return JsonValue.Create(Convert.ToInt64(value));
        if (type.IsPrimitive || value is string or decimal or DateTime or DateTimeOffset or Guid or TimeSpan)
            return JsonNode.Parse(JsonSerializer.Serialize(value, type));
        if (!visiting.Add(value)) throw new InvalidOperationException("Config defaults contain a cycle.");
        try
        {
            if (value is System.Collections.IDictionary dictionary)
            {
                var mapping = new JsonObject();
                foreach (System.Collections.DictionaryEntry pair in dictionary)
                    mapping[Convert.ToString(pair.Key, System.Globalization.CultureInfo.InvariantCulture)!] = ProjectDefaults(pair.Value, visiting);
                return mapping;
            }
            if (value is System.Collections.IEnumerable sequence)
            {
                var array = new JsonArray();
                foreach (var item in sequence) array.Add(ProjectDefaults(item, visiting));
                return array;
            }
            var result = new JsonObject();
            foreach (var property in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                if (property.CanRead && property.GetIndexParameters().Length == 0)
                    result[property.Name] = ProjectDefaults(property.GetValue(value), visiting);
            return result;
        }
        finally { visiting.Remove(value); }
    }

    /// <summary>
    /// 按与组合加载一致的路径校验一段 config YAML（YamlDotNet 大小写不敏感绑定 +
    /// DataAnnotations，collectible 程序集走无全局缓存的分支）。返回字段级问题列表；
    /// 空列表即通过。
    /// </summary>
    public static IReadOnlyList<PluginConfigIssue> ValidateConfigYaml(
        this PluginCatalog catalog,
        string name,
        string? configYaml)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var configType = catalog.ConfigTypeOf(name);
        if (configType is null)
        {
            return configYaml is null
                ? []
                : [new PluginConfigIssue("", $"Plugin '{name}' accepts no config.")];
        }

        object instance;
        if (configYaml is null)
        {
            try
            {
                instance = ConfigBinder.CreateDefault(configType);
            }
            catch (MissingMethodException)
            {
                return [new PluginConfigIssue("", $"{configType.Name} has no parameterless constructor.")];
            }
        }
        else
        {
            try
            {
                instance = ConfigBinder.BindYaml(configYaml, configType)
                    ?? ConfigBinder.CreateDefault(configType);
            }
            catch (YamlDotNet.Core.YamlException error)
            {
                return [new PluginConfigIssue("", $"Config does not bind to {configType.Name}: {error.Message}")];
            }
        }

        VolatileConfig.Materialize(instance, VolatileConfig.PathsFor(configType));

        var results = new List<ValidationResult>();
        return ConfigValidation.Validate(instance, results)
            ? []
            : results
                .SelectMany(result => result.MemberNames.DefaultIfEmpty(string.Empty),
                    (result, member) => new PluginConfigIssue(member, result.ErrorMessage ?? "invalid value"))
                .ToArray();
    }

    [RequiresUnreferencedCode("Dynamic schema enrichment inspects arbitrary config types.")]
    [RequiresDynamicCode("Dynamic schema enrichment may serialize default values.")]
    private static void Enrich(Type type, JsonObject schema)
    {
        if (!schema.TryGetPropertyValue("properties", out var propertiesNode)
            || propertiesNode is not JsonObject properties)
        {
            return;
        }

        JsonArray? required = null;
        foreach (var property in type.GetProperties(System.Reflection.BindingFlags.Public
             | System.Reflection.BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length != 0) continue;
            if (!properties.TryGetPropertyValue(property.Name, out var propertyNode)
                || propertyNode is not JsonObject propertySchema)
            {
                continue;
            }

            foreach (var attribute in property.GetCustomAttributes(inherit: true))
            {
                switch (attribute)
                {
                    case RequiredAttribute:
                        required ??= new JsonArray();
                        if (!required.Any(node => node is JsonValue value
                                && value.TryGetValue<string>(out var item)
                                && item == property.Name))
                        {
                            required.Add(JsonValue.Create(property.Name));
                        }

                        break;
                    case DisplayAttribute display:
                        if (display.GetName() is { } title) propertySchema["title"] = JsonValue.Create(title);
                        if (display.GetDescription() is { } description)
                        {
                            propertySchema["description"] = JsonValue.Create(description);
                        }

                        break;
                    case DefaultValueAttribute { Value: { } fallback }:
                        propertySchema["default"] = ProjectDefaults(fallback,
                            new HashSet<object>(ReferenceEqualityComparer.Instance));
                        break;
                }
            }

            ConfigSchemaConstraints.Apply(property, propertySchema);

            // 嵌套对象/数组元素递归：继续映射内层属性上的 DataAnnotations。
            var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            var schemaType = ConfigSchemaConstraints.SchemaType(propertySchema);
            if (schemaType == "object" && !propertyType.IsPrimitive && propertyType != typeof(string))
            {
                Enrich(propertyType, propertySchema);
            }
            else if (schemaType == "array" && propertySchema["items"] is JsonObject itemsSchema)
            {
                var elementType = propertyType.IsArray ? propertyType.GetElementType()
                    : propertyType.GetInterfaces().Append(propertyType)
                        .FirstOrDefault(candidate => candidate.IsGenericType
                            && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];
                if (elementType is not null) Enrich(elementType, itemsSchema);
            }
        }

        if (required is not null)
        {
            schema["required"] = required;
        }
    }
}
