using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;

namespace Cordis.Loader;

/// <summary>
/// Reflection support for schema-declared volatile config fields — the C# port
/// of upstream schemastery <c>.volatile()</c> + cosmokit <c>volatileEntries</c>/
/// <c>updateVolatile</c>/<c>deepEqual</c>. A config property typed
/// <see cref="VolatileRef{T}"/> declares its object path volatile: the Loader
/// discovers the path set straight from the config type, so the property type
/// is the single source of truth (D-D12 FOLLOW).
/// </summary>
public static class VolatileConfig
{
    private static readonly HashSet<Type> SimpleTypes =
    [
        typeof(string), typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan),
        typeof(Guid), typeof(Uri), typeof(decimal), typeof(DateOnly), typeof(TimeOnly),
    ];

    // ConditionalWeakTable 键控：collectible ALC 的 config 类型可以随卸载回收，
    // 静态缓存不钉住插件类型（共享身份边界纪律）。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, CachedPaths>
        s_paths = new();

    private sealed class CachedPaths
    {
        public required IReadOnlyList<string[]> Paths { get; init; }
        public required IReadOnlyList<string[]> SecretPaths { get; init; }
    }

    /// <summary>
    /// Object paths of the volatile properties declared by <paramref name="configType"/>.
    /// Volatile fields require a fixed object path: one nested beneath a
    /// collection element or another volatile field is rejected.
    /// </summary>
    public static IReadOnlyList<string[]> PathsFor(Type? configType)
    {
        if (configType is null) return [];
        if (ConfigAdapterRegistry.TryGet(configType, out var adapter)) return adapter.VolatilePaths;
        if (!LoaderRuntimeSwitches.EnableReflectionConfig) return [];
        return s_paths.GetValue(configType, CollectPathsCached).Paths;
    }

    /// <summary>
    /// Object paths of <see cref="ConfigSecretAttribute"/>-annotated properties
    /// declared by <paramref name="configType"/> — the same fixed-path walk as
    /// <see cref="PathsFor"/>; secrets nested beneath a volatile field or
    /// collection are reported on their declared path.
    /// </summary>
    public static IReadOnlyList<string[]> SecretPathsFor(Type? configType)
    {
        if (configType is null) return [];
        if (ConfigAdapterRegistry.TryGet(configType, out var adapter)) return adapter.SecretPaths;
        if (!LoaderRuntimeSwitches.EnableReflectionConfig) return [];
        return s_paths.GetValue(configType, CollectPathsCached).SecretPaths;
    }

    /// <summary>The snapshot type inside a <see cref="VolatileRef{T}"/> property type.</summary>
    public static Type InnerType(Type volatileType) => VolatileFactory.InnerType(volatileType);

    private static CachedPaths CollectPathsCached(Type configType)
    {
        if (!LoaderRuntimeSwitches.EnableReflectionConfig)
            return new CachedPaths { Paths = [], SecretPaths = [] };
        return CollectPathsCachedByReflection(configType);
    }

    [RequiresUnreferencedCode("Dynamic volatile path discovery requires reflection.")]
    private static CachedPaths CollectPathsCachedByReflection(Type configType)
        => new()
        {
            Paths = CollectPaths(configType),
            SecretPaths = CollectSecretPaths(configType),
        };

    [RequiresUnreferencedCode("Dynamic secret path discovery requires reflection.")]
    private static IReadOnlyList<string[]> CollectSecretPaths(Type configType)
    {
        var paths = new List<string[]>();
        VisitSecrets(configType, prefix: [], paths, new HashSet<Type>());
        return paths;
    }

    [RequiresUnreferencedCode("Dynamic secret path discovery requires reflection.")]
    private static void VisitSecrets(Type type, List<string> prefix, List<string[]> paths, HashSet<Type> visiting)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (IsVolatileType(type))
        {
            // secret 字段嵌在 volatile snapshot 内：路径到 snapshot 子属性。
            var inner = VolatileFactory.InnerType(type);
            if (visiting.Add(inner))
            {
                VisitSecrets(inner, prefix, paths, visiting);
                visiting.Remove(inner);
            }

            return;
        }

        if (IsSimple(type)) return;
        if (IsSequence(type))
        {
            var element = ElementType(type);
            if (visiting.Add(element))
            {
                VisitSecrets(element, prefix, paths, visiting);
                visiting.Remove(element);
            }

            return;
        }

        if (!visiting.Add(type)) return;
        try
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanRead || property.GetIndexParameters().Length != 0) continue;
                var next = new List<string>(prefix) { property.Name };
                if (property.GetCustomAttribute<ConfigSecretAttribute>() is not null)
                {
                    paths.Add(next.ToArray());
                }

                VisitSecrets(property.PropertyType, next, paths, visiting);
            }
        }
        finally
        {
            visiting.Remove(type);
        }
    }

    /// <summary>Whether any value of <paramref name="type"/> can carry a volatile field.</summary>
    public static bool IsVolatileType(Type type)
        => typeof(IVolatile).IsAssignableFrom(type);

    [RequiresUnreferencedCode("Dynamic volatile path discovery requires reflection.")]
    private static IReadOnlyList<string[]> CollectPaths(Type configType)
    {
        var paths = new List<string[]>();
        Visit(configType, prefix: [], paths, blocked: false, visiting: new HashSet<Type>());
        return paths;
    }

    [RequiresUnreferencedCode("Dynamic volatile path discovery requires reflection.")]
    private static void Visit(Type type, List<string> prefix, List<string[]> paths, bool blocked, HashSet<Type> visiting)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (IsVolatileType(type))
        {
            if (blocked)
            {
                throw new CompositionException(
                    "volatile fields require a fixed object path without an enclosing volatile field");
            }

            paths.Add(prefix.ToArray());
            var inner = VolatileFactory.InnerType(type);
            if (visiting.Add(inner))
            {
                Visit(inner, prefix, paths, blocked: true, visiting);
                visiting.Remove(inner);
            }

            return;
        }

        if (IsSimple(type))
        {
            return;
        }

        if (IsSequence(type))
        {
            var element = ElementType(type);
            if (visiting.Add(element))
            {
                Visit(element, prefix, paths, blocked: true, visiting);
                visiting.Remove(element);
            }

            return;
        }

        if (!visiting.Add(type))
        {
            // A recursive shape must not re-walk itself; a volatile field reached
            // through a cycle has no fixed path and is reported on its first visit.
            return;
        }

        try
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanRead || property.GetIndexParameters().Length != 0) continue;
                Visit(property.PropertyType, [.. prefix, property.Name], paths, blocked, visiting);
            }
        }
        finally
        {
            visiting.Remove(type);
        }
    }

    /// <summary>Reads the property-path value inside a bound config instance.</summary>
    public static object? GetAt(object? root, IReadOnlyList<string> path)
    {
        if (root is null) return null;
        if (!LoaderRuntimeSwitches.EnableReflectionConfig)
            throw new NotSupportedException("Dynamic GetAt requires reflection config binding.");
        return GetAtByReflection(root, path);
    }

    [RequiresUnreferencedCode("Dynamic property path access requires reflection.")]
    private static object? GetAtByReflection(object root, IReadOnlyList<string> path)
    {
        object? current = root;
        foreach (var segment in path)
        {
            if (current is null) return null;
            var property = current.GetType().GetProperty(
                segment, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (property is null || !property.CanRead) return null;
            current = property.GetValue(current);
        }

        return current;
    }

    /// <summary>
    /// Creates references for declared volatile paths the binder left null —
    /// upstream <c>.volatile()</c> output is always a reference even when the
    /// field is absent (<c>Volatile&lt;T | undefined&gt;</c>). A path whose
    /// intermediate object or writable leaf is missing is skipped.
    /// </summary>
    public static void Materialize(object? config, IReadOnlyList<string[]> paths)
    {
        if (config is null) return;
        if (ConfigAdapterRegistry.TryGet(config.GetType(), out var adapter))
        {
            adapter.MaterializeVolatile(config);
            return;
        }
        if (paths.Count == 0) return;
        if (!LoaderRuntimeSwitches.EnableReflectionConfig)
            throw new NotSupportedException($"No generated config adapter registered for '{config.GetType().FullName}'.");
        MaterializeByReflection(config, paths);
    }

    [RequiresUnreferencedCode("Dynamic volatile materialization requires reflection.")]
    [RequiresDynamicCode("Dynamic volatile materialization may construct generic VolatileRef<T>.")]
    private static void MaterializeByReflection(object config, IReadOnlyList<string[]> paths)
    {
        foreach (var path in paths)
        {
            var parent = config;
            for (var index = 0; index < path.Length - 1 && parent is not null; index++)
            {
                parent = GetAt(parent, [path[index]]);
            }

            if (parent is null) continue;
            var property = parent.GetType().GetProperty(
                path[^1], BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (property is null || !property.CanWrite || property.GetIndexParameters().Length != 0) continue;
            if (!IsVolatileType(property.PropertyType) || property.GetValue(parent) is not null) continue;
            var inner = VolatileFactory.InnerType(property.PropertyType);
            property.SetValue(parent, VolatileFactory.Create(
                inner, inner.IsValueType ? Activator.CreateInstance(inner) : null));
        }
    }

    /// <summary>
    /// Re-validates a resolved volatile-update candidate; throws
    /// <see cref="CompositionException"/> like render-time binding.
    /// </summary>
    public static void Validate(object? instance)
    {
        if (instance is null) return;
        var results = new List<ValidationResult>();
        if (ConfigValidation.Validate(instance, results))
        {
            return;
        }

        var details = string.Join(
            Environment.NewLine,
            results.Select(result =>
                $"  - {string.Join(", ", result.MemberNames)}: {result.ErrorMessage}"));
        throw new CompositionException(
            $"Invalid volatile config candidate:{Environment.NewLine}{details}");
    }

    /// <summary>
    /// Collects the live volatile references inside a bound config instance
    /// along the paths declared by its type.
    /// </summary>
    public static IReadOnlyList<(string[] Path, IVolatile Ref)> References(
        object? config, IReadOnlyList<string[]> paths)
    {
        var result = new List<(string[] Path, IVolatile Ref)>(paths.Count);
        foreach (var path in paths)
        {
            if (GetAt(config, path) is IVolatile reference)
            {
                result.Add((path, reference));
            }
        }

        return result;
    }

    /// <summary>
    /// Recursive equality where two volatile references compare equal regardless
    /// of payload — the C# port of upstream <c>deepEqual</c>. Cycles on the
    /// left-hand side make the values unequal.
    /// </summary>
    public static bool DeepEqual(object? a, object? b)
    {
        var ancestors = new HashSet<object>(ReferenceEqualityComparer.Instance);
        return Compare(a, b);

        bool Compare(object? left, object? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is IVolatile || right is IVolatile) return left is IVolatile && right is IVolatile;
            if (left is null || right is null) return false;
            if (left is JsonElement element && right is JsonElement candidate)
            {
                // 未设置（default）或载体 JsonDocument 已 dispose 的 JsonElement 在
                // DeepEquals 上会抛 InvalidOperationException / ObjectDisposedException：
                // 同一载体的同一位置先按 Equals 判等（两个 default 元素语义上就是
                // 同一个“未设置”），否则任一无效即不等——不得把“无法比较”升级成
                // composition 提交失败。
                if (element.Equals(candidate))
                {
                    return true;
                }

                try
                {
                    return JsonElement.DeepEquals(element, candidate);
                }
                catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
                {
                    return false;
                }
            }
            var type = left.GetType();
            if (type != right.GetType()) return false;
            if (IsSimple(type) || typeof(Delegate).IsAssignableFrom(type)) return left.Equals(right);
            if (!ancestors.Add(left)) return false;
            try
            {
                if (left is IDictionary dictionary && right is IDictionary mapping)
                {
                    if (dictionary.Count != mapping.Count) return false;
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        if (!mapping.Contains(entry.Key)) return false;
                        if (!Compare(entry.Value, mapping[entry.Key])) return false;
                    }

                    return true;
                }

                if (left is IEnumerable sequence && right is IEnumerable other && type != typeof(string))
                {
                    var first = sequence.GetEnumerator();
                    var second = other.GetEnumerator();
                    using var firstDisposable = first as IDisposable;
                    using var secondDisposable = second as IDisposable;
                    while (true)
                    {
                        var moved = first.MoveNext();
                        if (moved != second.MoveNext()) return false;
                        if (!moved) return true;
                        if (!Compare(first.Current, second.Current)) return false;
                    }
                }

                foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!property.CanRead || property.GetIndexParameters().Length != 0) continue;
                    if (!Compare(property.GetValue(left), property.GetValue(right))) return false;
                }

                return true;
            }
            finally
            {
                ancestors.Remove(left);
            }
        }
    }

    private static bool IsSimple(Type type)
        => type.IsPrimitive || type.IsEnum || SimpleTypes.Contains(type) || type == typeof(object);

    private static bool IsSequence(Type type)
        => type != typeof(string) && type != typeof(object) && typeof(IEnumerable).IsAssignableFrom(type);

    private static Type ElementType(Type type)
        => type.IsArray
            ? type.GetElementType()!
            : type.IsGenericType
                ? type.GetGenericArguments()[^1]
                : typeof(object);
}

/// <summary>
/// Binds YAML config values into <see cref="VolatileRef{T}"/> references: the
/// serialized value describes the inner snapshot; the property type declares
/// the field volatile. The source YAML never mentions the reference itself.
/// </summary>
internal sealed class VolatileConfigYamlTypeConverter : YamlDotNet.Serialization.IYamlTypeConverter
{
    /// <inheritdoc />
    public bool Accepts(Type type)
        => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(VolatileRef<>);

    /// <inheritdoc />
    public object? ReadYaml(
        YamlDotNet.Core.IParser parser,
        Type type,
        YamlDotNet.Serialization.ObjectDeserializer rootDeserializer)
    {
        var inner = VolatileFactory.InnerType(type);
        return VolatileFactory.Create(inner, rootDeserializer(inner));
    }

    /// <inheritdoc />
    public void WriteYaml(
        YamlDotNet.Core.IEmitter emitter,
        object? value,
        Type type,
        YamlDotNet.Serialization.ObjectSerializer serializer)
        => serializer(value is IVolatile reference ? reference.Get() : null);
}

/// <summary>
/// Binds YAML subtrees into <see cref="JsonElement"/> fields (used by free-form
/// volatile fields such as a provider table): the untyped YAML is bound as
/// <see cref="object"/> (maps, lists, tag-resolved scalars), then translated into
/// a JSON tree. Writes expand the element back into plain objects so the YAML
/// file stays an ordinary mapping.
/// </summary>
internal sealed class JsonElementYamlTypeConverter : YamlDotNet.Serialization.IYamlTypeConverter
{
    /// <inheritdoc />
    public bool Accepts(Type type)
        => type == typeof(JsonElement) || type == typeof(List<JsonElement>);

    /// <inheritdoc />
    public object? ReadYaml(
        YamlDotNet.Core.IParser parser,
        Type type,
        YamlDotNet.Serialization.ObjectDeserializer rootDeserializer)
    {
        // rootDeserializer(typeof(object)) 会把所有无标签标量给成 string（YamlDotNet
        // 不对 object 做类型嗅探），必须按事件流自己走 —— 与 CompositionLoader.ToJson
        // 同一套 Plain scalar 强转表，保持 typed 语义（complete: true 是 bool）。
        var node = ReadNode(parser);
        if (type == typeof(List<JsonElement>))
        {
            return node is JsonArray sequence
                ? sequence.Select(item => JsonSerializer.SerializeToElement(item)).ToList()
                : new List<JsonElement>();
        }

        return JsonSerializer.SerializeToElement(node);
    }

    /// <inheritdoc />
    public void WriteYaml(
        YamlDotNet.Core.IEmitter emitter,
        object? value,
        Type type,
        YamlDotNet.Serialization.ObjectSerializer serializer)
        => serializer(value is JsonElement element ? FromElement(element) : value);

    private static JsonNode? ReadNode(YamlDotNet.Core.IParser parser)
    {
        if (parser.TryConsume<YamlDotNet.Core.Events.Scalar>(out var scalar))
        {
            var text = scalar.Value ?? string.Empty;
            if (scalar.Style == YamlDotNet.Core.ScalarStyle.Plain)
            {
                if (text is "~" or "null" or "Null" or "NULL" or "")
                {
                    return null;
                }

                if (text is "true" or "True" or "TRUE")
                {
                    return JsonValue.Create(true);
                }

                if (text is "false" or "False" or "FALSE")
                {
                    return JsonValue.Create(false);
                }

                // JSON 数字原样保存在 JsonElement 中，避免先转 double 舍入大整数或 decimal。
                if (text.Length > 0 && (char.IsAsciiDigit(text[0]) || text[0] == '-'))
                {
                    try
                    {
                        var number = JsonNode.Parse(text);
                        if (number is JsonValue && number.GetValueKind() == JsonValueKind.Number)
                            return number;
                    }
                    catch (JsonException) { }
                }

                if (long.TryParse(
                    text,
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var integer))
                {
                    return JsonValue.Create(integer);
                }

                if (double.TryParse(
                    text,
                    System.Globalization.NumberStyles.Float | System.Globalization.NumberStyles.AllowThousands,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var floating)
                    && !double.IsNaN(floating) && !double.IsInfinity(floating))
                {
                    return JsonValue.Create(floating);
                }
            }

            return JsonValue.Create(text);
        }

        if (parser.TryConsume<YamlDotNet.Core.Events.SequenceStart>(out _))
        {
            var sequence = new JsonArray();
            while (!parser.TryConsume<YamlDotNet.Core.Events.SequenceEnd>(out _))
            {
                sequence.Add(ReadNode(parser));
            }

            return sequence;
        }

        if (parser.TryConsume<YamlDotNet.Core.Events.MappingStart>(out _))
        {
            var mapping = new JsonObject();
            while (!parser.TryConsume<YamlDotNet.Core.Events.MappingEnd>(out _))
            {
                var key = ReadNode(parser) switch
                {
                    JsonValue value when value.TryGetValue<string>(out var text) => text,
                    null => string.Empty,
                    var other => other.ToJsonString(),
                };
                mapping[key] = ReadNode(parser);
            }

            return mapping;
        }

        throw new YamlDotNet.Core.YamlException(
            "Unsupported YAML node in JsonElement config (anchors and tags are not supported).");
    }

    private static object? FromElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject()
            .ToDictionary(
                pair => pair.Name,
                pair => FromElement(pair.Value),
                StringComparer.Ordinal),
        JsonValueKind.Array => element.EnumerateArray().Select(FromElement).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var whole) ? whole : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}
