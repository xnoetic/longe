using System.Collections;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis;

namespace Cordis.Loader;

/// <summary>
/// One projected config-type schema: the root object placed under the chosen
/// <c>$defs</c> name, the shared/nested type definitions it references, whether a
/// row may omit <c>config:</c> for it, and every place static projection gave up precision.
/// </summary>
/// <param name="Definitions"><c>$defs</c> entries; the root type's schema sits under the name the caller chose.</param>
/// <param name="AcceptsMissing">
/// Whether a composition row may omit <c>config:</c> — the type has a parameterless
/// constructor and no <see cref="RequiredAttribute"/> members (upstream's
/// <c>meta.required</c>-driven required-configs rule).
/// </param>
/// <param name="Limitations">Positions where validation still requires the real binder.</param>
public sealed record TypeSchemaProjection(
    IReadOnlyDictionary<string, JsonNode> Definitions,
    bool AcceptsMissing,
    IReadOnlyList<string> Limitations);

/// <summary>
/// Reflects a catalog config type (<c>Register&lt;TConfig&gt;</c>) into JSON Schema 2020-12
/// without constructing the plugin or binding row configs — the longe counterpart of
/// upstream <c>projector.ts</c> over native Schemastery graphs. <see cref="VolatileRef{T}"/>
/// members unwrap to their snapshot type and carry <c>x-cordis.volatile</c> (the same
/// reflection <see cref="VolatileConfig"/> performs, per D-D12);
/// <see cref="ConfigSecretAttribute"/> members carry <c>x-cordis.secret</c>. Every scalar
/// value position additionally accepts the inert <c>${ENV}</c> marker through
/// <c>#/$defs/envExpression</c> — substitution happens at load, never during projection.
/// </summary>
public static class ConfigTypeProjector
{
    /// <summary>The lazy env-substitution marker reference used at scalar value positions.</summary>
    public const string EnvExpressionRef = "#/$defs/envExpression";

    /// <summary>The shared <c>$defs</c> name for the inert env-expression marker.</summary>
    public const string EnvExpressionDefName = "envExpression";

    /// <summary>
    /// The shared <c>envExpression</c> <c>$defs</c> entry — the inert <c>${VAR}</c> /
    /// <c>${VAR:-fallback}</c> scalar accepted at every scalar position (upstream
    /// <c>loaderExpression</c>). Each call returns a fresh node so callers can attach it
    /// without cloning.
    /// </summary>
    public static JsonObject EnvExpressionSchema()
        => new()
        {
            ["type"] = "string",
            ["pattern"] = "\\$\\{[A-Za-z_][A-Za-z0-9_]*(:-[^}]*)?\\}",
            ["description"] =
                "Inert ${VAR} or ${VAR:-fallback} scalar from the composition parser. " +
                "Its value is substituted only when a real load binds the document; " +
                "this schema treats the marker as opaque.",
        };

    private static readonly HashSet<Type> IntegerTypes =
    [
        typeof(sbyte), typeof(byte), typeof(short), typeof(ushort),
        typeof(int), typeof(uint), typeof(long), typeof(ulong),
    ];

    private static readonly HashSet<Type> NumberTypes =
        [typeof(float), typeof(double), typeof(decimal)];

    private static readonly HashSet<Type> StringScalarTypes =
    [
        typeof(Guid), typeof(Uri), typeof(DateTime), typeof(DateTimeOffset),
        typeof(TimeSpan), typeof(DateOnly), typeof(TimeOnly),
    ];

    /// <summary>
    /// Projects <paramref name="configType"/> into a <c>$defs</c> fragment whose root entry
    /// is <paramref name="prefix"/> (e.g. <c>config0</c>). Shared and recursive member types
    /// become sibling definitions named <c>{prefix}{TypeName}</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The type is unprojectable (e.g. a volatile field beneath a collection or another
    /// volatile field — the same rejection <see cref="VolatileConfig.PathsFor"/> applies at bind).
    /// </exception>
    public static TypeSchemaProjection Project(Type configType, string prefix)
    {
        ArgumentNullException.ThrowIfNull(configType);
        ArgumentException.ThrowIfNullOrEmpty(prefix);

        if (ConfigAdapterRegistry.TryGet(configType, out var adapter))
        {
            var definitions = new Dictionary<string, JsonNode> { [prefix] = adapter.ExportSchema() };
            return new TypeSchemaProjection(definitions, AcceptsMissing: true, Limitations: []);
        }
        if (!LoaderRuntimeSwitches.EnableReflectionConfig)
            throw new NotSupportedException(
                $"No compile-time generated config schema adapter registered for '{configType.FullName}'.");
        return ProjectByReflection(configType, prefix);
    }

    [RequiresUnreferencedCode("Dynamic config schema projection uses reflection.")]
    [RequiresDynamicCode("Dynamic config schema projection uses JSON reflection.")]
    private static TypeSchemaProjection ProjectByReflection(Type configType, string prefix)
    {
        // 与 loader 同源的 volatile 放置校验：坏的嵌套 volatile 在收集期就判 error，
        // 不等 mount（上游 validateVolatilePlacement 同位）。
        VolatileConfig.PathsFor(configType);

        var projector = new Projector(prefix);
        var root = projector.Visit(configType, "config", strict: false, defName: prefix);
        var definitions = new Dictionary<string, JsonNode>(projector.Definitions);
        if (!definitions.ContainsKey(prefix))
        {
            // 非 object 根（标量/数组/dict）不经 $defs，直接落到 prefix 名下。
            definitions[prefix] = root;
        }
        return new TypeSchemaProjection(
            definitions,
            projector.AcceptsMissing(configType),
            Limitations: projector.Limitations.Distinct(StringComparer.Ordinal).ToArray());
    }

    private sealed class Projector
    {
        private readonly string _prefix;
        private readonly Dictionary<string, JsonNode> _definitions = new(StringComparer.Ordinal);
        private readonly Dictionary<Type, string> _sharedNames = new();
        private readonly HashSet<string> _usedNames = new(StringComparer.Ordinal);
        private readonly List<string> _limitations = [];
        private int _sharedCounter;

        public Projector(string prefix) => _prefix = prefix;

        public IReadOnlyDictionary<string, JsonNode> Definitions => _definitions;

        public IReadOnlyList<string> Limitations => _limitations;

        [RequiresUnreferencedCode("Dynamic config schema projection uses reflection.")]
        [RequiresDynamicCode("Dynamic config schema projection uses JSON reflection.")]
        public bool AcceptsMissing(Type configType)
            => configType.GetConstructor(Type.EmptyTypes) is not null
                && !configType
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Any(property => property.GetCustomAttribute<RequiredAttribute>() is not null);

        /// <summary>
        /// Projects a type at one value position. Object types become named
        /// <c>$defs</c> (deduplicated and recursion-safe); scalar positions return an
        /// <c>anyOf</c> that additionally admits the env-expression marker.
        /// </summary>
        [RequiresUnreferencedCode("Dynamic config schema projection uses reflection.")]
        [RequiresDynamicCode("Dynamic config schema projection uses JSON reflection.")]
        public JsonObject Visit(Type type, string path, bool strict, string? defName = null)
        {
            var underlying = Nullable.GetUnderlyingType(type);
            var nullable = underlying is not null;
            type = underlying ?? type;

            if (VolatileConfig.IsVolatileType(type))
            {
                if (strict)
                {
                    throw new InvalidOperationException(
                        $"{path}: volatile fields require a fixed object path without an enclosing volatile field");
                }

                var inner = VolatileConfig.InnerType(type);
                var projected = Visit(inner, path, strict: true);
                Annotate(projected, "volatile", true);
                return projected;
            }

            if (type == typeof(string))
            {
                return WrapLeaf(new JsonObject { ["type"] = "string" }, nullable);
            }

            if (type == typeof(bool))
            {
                return WrapLeaf(new JsonObject { ["type"] = "boolean" }, nullable);
            }

            if (IntegerTypes.Contains(type))
            {
                return WrapLeaf(new JsonObject { ["type"] = "integer" }, nullable);
            }

            if (NumberTypes.Contains(type))
            {
                return WrapLeaf(new JsonObject { ["type"] = "number" }, nullable);
            }

            if (StringScalarTypes.Contains(type) || type.IsEnum || type == typeof(byte[]))
            {
                var core = new JsonObject { ["type"] = "string" };
                if (type.IsEnum)
                {
                    core["enum"] = new JsonArray(
                        Enum.GetNames(type).Select(name => (JsonNode)name).ToArray());
                }

                return WrapLeaf(core, nullable);
            }

            if (type == typeof(object) || type == typeof(JsonElement)
                || type == typeof(JsonNode) || type == typeof(JsonObject)
                || type == typeof(JsonValue) || type == typeof(JsonArray))
            {
                return WrapLeaf(new JsonObject(), nullable);
            }

            if (TryGetStringDictionary(type, out var valueType))
            {
                var values = Visit(valueType!, $"{path}/values", strict: true);
                return new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = values,
                };
            }

            if (TryGetSequenceElement(type, out var element))
            {
                var items = Visit(element!, $"{path}/items", strict: true);
                return new JsonObject { ["type"] = "array", ["items"] = items };
            }

            if (IsPlainObject(type))
            {
                return VisitObject(type, path, strict, defName);
            }

            _limitations.Add($"{path}: type {type.Name} is not statically projected");
            var fallback = new JsonObject();
            Annotate(fallback, "type", type.Name);
            return WrapLeaf(fallback, nullable);
        }

        /// <summary>
        /// A scalar leaf gets <c>anyOf</c> alternatives: the projected core type, an
        /// explicit <c>null</c> when the position is nullable, and the lazy
        /// <c>${ENV}</c> marker. Container/<c>$ref</c> positions never take the marker —
        /// a substituted string cannot bind an object or array.
        /// </summary>
        private static JsonObject WrapLeaf(JsonObject core, bool nullable)
        {
            var typeName = core["type"]?.GetValue<string>();
            if (typeName is "object" or "array" || core["$ref"] is not null)
            {
                return core;
            }

            var alternatives = new JsonArray { (JsonNode)core };
            if (nullable)
            {
                alternatives.Add((JsonNode)new JsonObject { ["type"] = "null" });
            }

            alternatives.Add((JsonNode)new JsonObject { ["$ref"] = EnvExpressionRef });
            return new JsonObject { ["anyOf"] = alternatives };
        }

        /// <summary>The inner branch of a leaf wrapper, or the schema itself for containers.</summary>
        private static JsonObject CoreOf(JsonObject member)
            => member["anyOf"] is JsonArray { Count: > 0 } alternatives
                && alternatives[0] is JsonObject first
                ? first
                : member;

        /// <summary>Admits explicit null beside the existing branches of a non-required member.</summary>
        private static void AcceptNull(JsonObject member)
        {
            if (member["anyOf"] is JsonArray alternatives)
            {
                // null 插在惰性标记之前，保持 core | null | envExpr 的读取顺序。
                var insertion = alternatives.Count;
                for (var index = 0; index < alternatives.Count; index++)
                {
                    if (alternatives[index]?["$ref"]?.GetValue<string>() == EnvExpressionRef)
                    {
                        insertion = index;
                        break;
                    }
                }

                if (!alternatives.OfType<JsonObject>().Any(
                        item => item["type"]?.GetValue<string>() == "null"))
                {
                    alternatives.Insert(insertion, new JsonObject { ["type"] = "null" });
                }

                return;
            }

            member["anyOf"] = new JsonArray(member.DeepClone(), new JsonObject { ["type"] = "null" });
            foreach (var key in member.ToArray())
            {
                if (key.Key != "anyOf")
                {
                    member.Remove(key.Key);
                }
            }
        }

        [RequiresUnreferencedCode("Dynamic config schema projection uses reflection.")]
        [RequiresDynamicCode("Dynamic config schema projection uses JSON reflection.")]
        private JsonObject VisitObject(Type type, string path, bool strict, string? defName)
        {
            if (defName is null && _sharedNames.TryGetValue(type, out var shared))
            {
                return new JsonObject { ["$ref"] = $"#/$defs/{shared}" };
            }

            var name = defName ?? SharedName(type);
            // 根类型也登记进 shared 表：指向自身的递归成员回引到 prefix 名下，
            // 不再复制一份独立 def。
            _sharedNames[type] = name;
            if (defName is not null)
            {
                _usedNames.Add(name);
            }

            var properties = new JsonObject();
            var required = new JsonArray();
            object? probe = null;
            if (type.GetConstructor(Type.EmptyTypes) is not null)
            {
                try
                {
                    probe = Activator.CreateInstance(type);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    _limitations.Add(
                        $"{path}: default probe for {type.Name} threw; property defaults omitted");
                }
            }

            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanRead || !property.CanWrite
                    || property.SetMethod?.IsPublic != true
                    || property.GetIndexParameters().Length != 0)
                {
                    continue;
                }

                var propertyPath = $"{path}/{property.Name}";
                var member = Visit(property.PropertyType, propertyPath, strict: false);
                var isRequired = property.GetCustomAttribute<RequiredAttribute>() is not null;
                ConfigSchemaConstraints.Apply(property, CoreOf(member),
                    reason => _limitations.Add($"{propertyPath}: {reason}"));
                if (property.GetCustomAttribute<ConfigSecretAttribute>() is not null)
                {
                    Annotate(member, "secret", true);
                }

                if (property.GetCustomAttribute<DescriptionAttribute>()?.Description is { } described)
                {
                    member["description"] = described;
                }
                else if (property.GetCustomAttribute<DisplayAttribute>()?.Description is { } displayed)
                {
                    member["description"] = displayed;
                }

                if (probe is not null && TryProbe(property, probe, propertyPath, out var fallback))
                {
                    member["default"] = fallback;
                }

                // 缺省/非 Required 字段按上游 nullable(core) 语义接收显式 null。
                if (!isRequired)
                {
                    AcceptNull(member);
                }
                else
                {
                    required.Add((JsonNode)JsonValue.Create(property.Name));
                }

                properties[property.Name] = member;
            }

            var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
            if (required.Count > 0)
            {
                schema["required"] = required;
            }

            _definitions[name] = schema;
            return new JsonObject { ["$ref"] = $"#/$defs/{name}" };
        }

        private string SharedName(Type type)
        {
            var candidate = $"{_prefix}{Sanitize(type.Name)}";
            while (_usedNames.Contains(candidate) || _definitions.ContainsKey(candidate))
            {
                candidate = $"{_prefix}{Sanitize(type.Name)}_{++_sharedCounter}";
            }

            _usedNames.Add(candidate);
            return candidate;
        }

        [RequiresUnreferencedCode("Dynamic default probing uses reflection.")]
        [RequiresDynamicCode("Dynamic default probing uses JSON reflection.")]
        private bool TryProbe(PropertyInfo property, object instance, string path, out JsonNode fallback)
        {
            fallback = null!;
            object? snapshot;
            try
            {
                snapshot = property.GetValue(instance);
                if (snapshot is IVolatile volatileReference)
                {
                    snapshot = volatileReference.Get();
                }
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                _limitations.Add($"{path}: default probe threw ({failure.Message}); default omitted");
                return false;
            }

            if (snapshot is not null && snapshot.GetType().IsEnum)
            {
                fallback = JsonValue.Create(snapshot.ToString())!;
                return true;
            }

            var snapshotType = snapshot?.GetType();
            if (snapshotType is not null && snapshotType.Assembly.IsCollectible)
            {
                // collectible ALC 的运行时 Type 不能进 STJ 的进程级反射元数据
                // 缓存（共享身份边界纪律）：探测值投影为宿主侧 JSON 节点。
                fallback = ProjectSnapshot(snapshot, new HashSet<object>(ReferenceEqualityComparer.Instance))!;
                return true;
            }

            try
            {
                // 自建 options 实例：元数据缓存随 options 可回收，不落到共享
                // JsonSerializerOptions.Default 上（同 PluginCatalogIntrospection 口径）。
                fallback = snapshot is null
                    ? JsonValue.Create((string?)null)!
                    : JsonSerializer.SerializeToNode(snapshot, snapshotType!, new JsonSerializerOptions
                    {
                        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
                    })!;
                return true;
            }
            catch (Exception failure) when (failure is JsonException or NotSupportedException or InvalidOperationException)
            {
                _limitations.Add($"{path}: default is not JSON-compatible; annotation omitted");
                return false;
            }
        }

        // collectible 程序集的快照不经过 STJ：递归投影为宿主 JSON 节点，同
        // PluginCatalogIntrospection.ProjectDefaults 口径。不可投影成员按字符串
        // 兜底；循环引用截断为 null。
        [RequiresUnreferencedCode("Dynamic snapshot projection uses reflection.")]
        private static JsonNode? ProjectSnapshot(object? value, HashSet<object> visiting)
        {
            if (value is null)
            {
                return null;
            }

            var type = value.GetType();
            if (type.IsEnum)
            {
                return JsonValue.Create(value.ToString());
            }

            if (type.IsPrimitive || value is string or decimal or DateTime or DateTimeOffset or Guid or TimeSpan or Uri)
            {
                return JsonValue.Create(value.ToString());
            }

            if (!visiting.Add(value))
            {
                return null;
            }

            try
            {
                if (value is System.Collections.IDictionary dictionary)
                {
                    var obj = new JsonObject();
                    foreach (System.Collections.DictionaryEntry entry in dictionary)
                    {
                        obj[entry.Key?.ToString() ?? string.Empty] = ProjectSnapshot(entry.Value, visiting);
                    }

                    return obj;
                }

                if (value is System.Collections.IEnumerable sequence and not string)
                {
                    var array = new JsonArray();
                    foreach (var item in sequence)
                    {
                        array.Add(ProjectSnapshot(item, visiting));
                    }

                    return array;
                }

                var properties = new JsonObject();
                foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!property.CanRead || property.GetIndexParameters().Length != 0)
                    {
                        continue;
                    }

                    object? member;
                    try
                    {
                        member = property.GetValue(value);
                    }
                    catch (Exception failure) when (failure is not OutOfMemoryException)
                    {
                        continue;
                    }

                    properties[property.Name] = ProjectSnapshot(member, visiting);
                }

                return properties;
            }
            finally
            {
                visiting.Remove(value);
            }
        }

        private static void Annotate(JsonObject schema, string key, bool value)
        {
            var extension = schema["x-cordis"] as JsonObject ?? new JsonObject();
            extension[key] = JsonValue.Create(value);
            schema["x-cordis"] = extension;
        }

        private static void Annotate(JsonObject schema, string key, string value)
        {
            var extension = schema["x-cordis"] as JsonObject ?? new JsonObject();
            extension[key] = JsonValue.Create(value);
            schema["x-cordis"] = extension;
        }

        private static bool IsPlainObject(Type type)
            => type is { IsPrimitive: false, IsEnum: false }
                && !type.IsAssignableTo(typeof(IEnumerable));

        private static bool TryGetSequenceElement(
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type type, out Type? element)
        {
            element = null;
            if (type == typeof(string) || type.IsAssignableTo(typeof(IDictionary)))
            {
                return false;
            }

            if (type.IsArray && type.GetArrayRank() == 1)
            {
                element = type.GetElementType();
                return true;
            }

            var enumerable = type.IsGenericType
                    && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                ? type
                : type.GetInterfaces().FirstOrDefault(
                    candidate => candidate.IsGenericType
                        && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            if (enumerable is null)
            {
                return false;
            }

            element = enumerable.GetGenericArguments()[0];
            return true;
        }

        private static bool TryGetStringDictionary(
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type type, out Type? valueType)
        {
            valueType = null;
            var dictionary = type.IsGenericType && IsDictionaryShape(type.GetGenericTypeDefinition())
                ? type
                : type.GetInterfaces().FirstOrDefault(
                    candidate => candidate.IsGenericType
                        && IsDictionaryShape(candidate.GetGenericTypeDefinition()));
            if (dictionary is null)
            {
                return false;
            }

            var arguments = dictionary.GetGenericArguments();
            if (arguments[0] != typeof(string))
            {
                return false;
            }

            valueType = arguments[1];
            return true;
        }

        private static bool IsDictionaryShape(Type definition)
            => definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>)
                || definition == typeof(Dictionary<,>);

        private static string Sanitize(string name)
        {
            var builder = new System.Text.StringBuilder(name.Length);
            foreach (var character in name)
            {
                builder.Append(char.IsLetterOrDigit(character) ? character : '_');
            }

            return builder.ToString();
        }
    }
}
