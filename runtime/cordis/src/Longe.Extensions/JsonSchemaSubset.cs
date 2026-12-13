using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Core;

namespace Longe.Extensions;

/// <summary>
/// dsh <c>core/tools/json-schema.ts</c> 的 JsonNode 移植：被强制执行的 JSON Schema 子集。
/// 接受任意 JSON root、纯注解 schema（不约束 JSON）、单标量 <c>type</c>、object 的
/// <c>properties</c>/<c>required</c>/boolean <c>additionalProperties</c>、array 的
/// <c>items</c>、类型正确的标量 <c>enum</c>/<c>const</c> 以及 exact-one <c>oneOf</c>。
/// 不支持或错位的 keyword 一律拒绝而不是不 enforcement 地接受。violation 文案与上游逐字一致。
/// </summary>
public static class JsonSchemaSubset
{
    /// <summary>上游 <c>SCHEMA_TYPES</c>：合法单 type 字符串。</summary>
    public static readonly IReadOnlyList<string> SchemaTypes =
        ["object", "array", "string", "number", "integer", "boolean", "null"];

    private static readonly HashSet<string> ConstraintKeywords = new(StringComparer.Ordinal)
    {
        "type", "oneOf", "properties", "required", "additionalProperties", "items", "enum", "const",
    };

    private static readonly HashSet<string> AnnotationKeywords = new(StringComparer.Ordinal)
    {
        "description", "title", "default", "examples",
    };

    /// <summary>oneOf 旁边不允许出现的 keyword（顺序即 violation 顺序）。</summary>
    private static readonly string[] OneOfSiblingKeywords =
        ["properties", "required", "additionalProperties", "items", "enum", "const"];

    /// <summary>每个 type 允许声明的 constraint keyword（顺序即 violation 顺序）。</summary>
    private static readonly (string Key, string[] Types)[] AllowedFor =
    [
        ("properties", ["object"]),
        ("required", ["object"]),
        ("additionalProperties", ["object"]),
        ("items", ["array"]),
        ("enum", ["string", "number", "integer", "boolean", "null"]),
        ("const", ["string", "number", "integer", "boolean", "null"]),
    ];

    /// <summary>断言 raw schema 落在受支持子集内；violation 全量列出后一次抛出。</summary>
    /// <param name="schema">未受信的 JSON Schema。</param>
    /// <exception cref="JsonSchemaSubsetException">schema 越出子集。</exception>
    public static void AssertSupported(JsonNode? schema)
    {
        var violations = new List<string>();
        CheckSchemaNode(schema, "schema", violations, new HashSet<JsonNode>(ReferenceEqualityComparer.Instance));
        if (violations.Count > 0)
        {
            throw new JsonSchemaSubsetException(violations);
        }
    }

    /// <summary>
    /// 按已断言的 schema 校验候选值；对任意输入全函数，返回带路径的 violation 列表。
    /// </summary>
    /// <param name="schema"><see cref="AssertSupported"/> 已接受的 schema。</param>
    /// <param name="value">候选 JSON 值。</param>
    /// <param name="path">诊断里的 root 标签。</param>
    /// <returns>walk 顺序的全部 violation；空列表即合法。</returns>
    public static IReadOnlyList<string> ValidateValue(JsonNode? schema, JsonNode? value, string path = "value")
        => CheckValue(schema, value, path);

    /// <summary>
    /// 值是否是无损 JSON（null/string/bool/有限 number/JsonObject/JsonArray 递归）。
    /// 对应上游 <c>isJsonValue</c>：非 JSON 包裹的 JsonValue（GetValueKind 抛错）判否。
    /// </summary>
    /// <param name="value">候选值。</param>
    /// <returns>是否无损 JSON。</returns>
    public static bool IsLosslessJsonValue(JsonNode? value)
    {
        try
        {
            switch (value)
            {
                case null:
                    return true;
                case JsonObject record:
                    foreach (var pair in record)
                    {
                        if (!IsLosslessJsonValue(pair.Value))
                        {
                            return false;
                        }
                    }

                    return true;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        if (!IsLosslessJsonValue(item))
                        {
                            return false;
                        }
                    }

                    return true;
                case JsonValue scalar:
                    return KindOf(scalar) is JsonValueKind.String
                        or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null
                        || KindOf(scalar) == JsonValueKind.Number && IsJsonNumberScalar(scalar, allowNegativeZero: false);
                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>取一个节点的 JSON kind；非 JSON 包裹的 JsonValue（GetValueKind 抛错）按 Undefined 处理。</summary>
    internal static JsonValueKind KindOf(JsonNode? node)
    {
        try
        {
            return node?.GetValueKind() ?? JsonValueKind.Null;
        }
        catch (InvalidOperationException)
        {
            return JsonValueKind.Undefined;
        }
    }

    /// <summary>上游 <c>isJsonNumber</c>：有限 JSON number，排除 -0。</summary>
    private static bool IsJsonNumber(JsonNode? value)
        => KindOf(value) == JsonValueKind.Number && IsJsonNumberScalar(value, allowNegativeZero: false);

    /// <summary>
    /// 无损 JSON number 判定：上游 JS 侧按 double 解析，数字必须按 double
    /// 往返保真。JsonElement 背板核对 raw text/double 往返；CLR 包裹数字按类型
    /// 映射到无损域（int/double/有限 float 放行，long/ulong/decimal 校验往返）。
    /// </summary>
    /// <param name="value">候选 JsonValue。</param>
    /// <param name="allowNegativeZero">是否接受 <c>-0</c>（上游 <c>Object.is(value, -0)</c>）。</param>
    internal static bool IsLosslessJsonNumber(JsonNode? value, bool allowNegativeZero)
        => IsJsonNumberScalar(value, allowNegativeZero);

    private static bool IsJsonNumberScalar(JsonNode? value, bool allowNegativeZero)
    {
        if (value is not JsonValue scalar || KindOf(scalar) != JsonValueKind.Number)
        {
            return false;
        }

        try
        {
            var text = scalar.ToJsonString();
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                || !double.IsFinite(number))
            {
                return false;
            }

            var isInteger = text.IndexOfAny(new[] { '.', 'e', 'E' }) < 0;
            if (isInteger
                && (!BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)
                    || BigInteger.Abs(integer) > 9007199254740991))
            {
                // JavaScript Number cannot represent integers outside its safe range.
                return false;
            }

            return allowNegativeZero || !(number == 0.0 && text.Length > 0 && text[0] == '-');
        }
        catch
        {
            return false;
        }
    }

    /// <summary>上游 <c>scalarMatches</c>：标量是否满足声明的标量 type。</summary>
    private static bool ScalarMatches(string type, JsonNode? value)
    {
        switch (type)
        {
            case "string":
                return KindOf(value) == JsonValueKind.String;
            case "number":
                return IsJsonNumber(value);
            case "integer":
                return IsJsonNumber(value)
                    && value is JsonValue scalar
                    && scalar.TryGetValue<double>(out var number)
                    && number == Math.Truncate(number);
            case "boolean":
                return KindOf(value) is JsonValueKind.True or JsonValueKind.False;
            case "null":
                return KindOf(value) == JsonValueKind.Null;
            default:
                throw new InvalidOperationException($"JsonSchemaType '{type}' is not a scalar type.");
        }
    }

    /// <summary>SameValueZero 等价：按 kind 比较——null/string ordinal/bool/double.Equals（NaN==NaN、+0==-0）。</summary>
    private static bool ScalarEquals(JsonNode? a, JsonNode? b)
    {
        var kindA = KindOf(a);
        if (kindA != KindOf(b))
        {
            return false;
        }

        try
        {
            switch (kindA)
            {
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    return true;
                case JsonValueKind.String:
                    return string.Equals(
                        ((JsonValue)a!).GetValue<string>(),
                        ((JsonValue)b!).GetValue<string>(),
                        StringComparison.Ordinal);
                case JsonValueKind.True:
                case JsonValueKind.False:
                    return ((JsonValue)a!).GetValue<bool>() == ((JsonValue)b!).GetValue<bool>();
                case JsonValueKind.Number:
                    return ((JsonValue)a!).GetValue<double>().Equals(((JsonValue)b!).GetValue<double>());
                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>诊断路径：空串 root 显示为 arguments。</summary>
    private static string DiagnosticPath(string path)
        => path.Length == 0 ? "arguments" : path;

    /// <summary>对象属性路径：隐式 root 下不加前导点。</summary>
    private static string PropertyPath(string path, string key)
        => path.Length == 0 ? key : $"{path}.{key}";

    private static string Stringify(JsonNode? node)
        => node?.ToJsonString() ?? "null";

    /// <summary>
    /// 读 schema 节点的自有属性。上游 <c>Object.hasOwn(null, key)</c> 会抛 TypeError——
    /// null node 同样抛出；非 record（scalar/array）的 hasOwn 是 false，对应返回 false。
    /// </summary>
    private static bool HasOwn(JsonNode? node, string key, out JsonNode? value)
    {
        switch (node)
        {
            case null:
                throw new InvalidOperationException("Cannot read a property of a JSON null schema node.");
            case JsonObject record:
                return record.TryGetPropertyValue(key, out value);
            default:
                value = null;
                return false;
        }
    }

    private sealed class SchemaWalkTask
    {
        public string Kind = "";
        public JsonNode? Node;
        public string Path = "";
        public JsonNode? Properties;
    }

    private static SchemaWalkTask Enter(JsonNode? node, string path)
        => new() { Kind = "enter", Node = node, Path = path };

    /// <summary>object schema 的 required/additionalProperties 校验（在 properties 子树访问之后执行）。</summary>
    private static void CheckObjectSchemaTail(
        JsonObject node, string path, JsonNode? properties, List<string> violations)
    {
        if (node.TryGetPropertyValue("required", out var required))
        {
            if (required is not JsonArray requiredArray
                || requiredArray.Any(entry => KindOf(entry) != JsonValueKind.String))
            {
                violations.Add($"{path}.required must be an array of strings");
            }
            else
            {
                var declared = properties is JsonObject declaredProperties ? declaredProperties : null;
                foreach (var entry in requiredArray)
                {
                    var key = ((JsonValue)entry!).GetValue<string>();
                    if (declared is null || !declared.ContainsKey(key))
                    {
                        violations.Add($"{path}.required names \"{key}\" which is not in properties");
                    }
                }
            }
        }

        if (node.TryGetPropertyValue("additionalProperties", out var additional)
            && KindOf(additional) is not (JsonValueKind.True or JsonValueKind.False))
        {
            violations.Add($"{path}.additionalProperties must be a boolean");
        }
    }

    /// <summary>收集一棵 raw schema 树的全部 violation（显式栈，不用递归）。</summary>
    private static void CheckSchemaNode(
        JsonNode? root, string rootPath, List<string> violations, HashSet<JsonNode> seen)
    {
        var tasks = new Stack<SchemaWalkTask>();
        tasks.Push(Enter(root, rootPath));
        while (tasks.Count > 0)
        {
            var task = tasks.Pop();
            if (task.Kind == "leave")
            {
                seen.Remove(task.Node!);
                continue;
            }

            if (task.Kind == "one-of-tail")
            {
                foreach (var key in OneOfSiblingKeywords)
                {
                    if (((JsonObject)task.Node!).ContainsKey(key))
                    {
                        violations.Add($"{task.Path}.{key} is not supported beside oneOf");
                    }
                }

                continue;
            }

            if (task.Kind == "object-tail")
            {
                CheckObjectSchemaTail((JsonObject)task.Node!, task.Path, task.Properties, violations);
                continue;
            }

            var node = task.Node;
            var path = task.Path;
            if (node is not JsonObject record)
            {
                violations.Add($"{path} must be a schema object");
                continue;
            }

            if (!seen.Add(record))
            {
                violations.Add($"{path} is circular");
                continue;
            }

            tasks.Push(new SchemaWalkTask { Kind = "leave", Node = record });

            foreach (var pair in record)
            {
                var key = pair.Key;
                if (ConstraintKeywords.Contains(key))
                {
                    continue;
                }

                if (AnnotationKeywords.Contains(key))
                {
                    if (!IsLosslessJsonValue(pair.Value))
                    {
                        violations.Add($"{path}.{key} annotation must be lossless JSON data");
                    }

                    continue;
                }

                violations.Add($"{path}.{key} is not a supported keyword (subset: type/oneOf/properties/required/additionalProperties/items/enum/const + annotations)");
            }

            if (record.TryGetPropertyValue("description", out var description)
                && KindOf(description) != JsonValueKind.String)
            {
                violations.Add($"{path}.description must be a string");
            }

            if (record.TryGetPropertyValue("title", out var title)
                && KindOf(title) != JsonValueKind.String)
            {
                violations.Add($"{path}.title must be a string");
            }

            var hasType = record.TryGetPropertyValue("type", out var typeNode);
            var hasOneOf = record.TryGetPropertyValue("oneOf", out var oneOfNode);
            if (hasType && hasOneOf)
            {
                violations.Add($"{path} cannot declare both type and oneOf");
                continue;
            }

            if (!hasType && !hasOneOf)
            {
                foreach (var key in OneOfSiblingKeywords)
                {
                    if (record.ContainsKey(key))
                    {
                        violations.Add($"{path}.{key} requires type or oneOf");
                    }
                }

                continue;
            }

            if (hasOneOf)
            {
                tasks.Push(new SchemaWalkTask { Kind = "one-of-tail", Node = record, Path = path });
                if (oneOfNode is not JsonArray oneOf || oneOf.Count < 2)
                {
                    violations.Add($"{path}.oneOf must be an array of at least two schemas");
                }
                else
                {
                    for (var index = oneOf.Count - 1; index >= 0; index--)
                    {
                        tasks.Push(Enter(oneOf[index], $"{path}.oneOf[{index}]"));
                    }
                }

                continue;
            }

            if (KindOf(typeNode) != JsonValueKind.String
                || typeNode is not JsonValue typeValue
                || !typeValue.TryGetValue<string>(out var type)
                || !SchemaTypes.Contains(type))
            {
                violations.Add(typeNode is JsonArray
                    ? $"{path}.type must be a single type string (type arrays are not supported)"
                    : $"{path}.type must be one of {string.Join('/', SchemaTypes)}");
                continue;
            }

            foreach (var (key, types) in AllowedFor)
            {
                if (record.ContainsKey(key) && !types.Contains(type))
                {
                    violations.Add($"{path}.{key} is not supported on type \"{type}\"");
                }
            }

            switch (type)
            {
                case "object":
                    {
                        var properties = record.TryGetPropertyValue("properties", out var declared)
                            ? declared
                            : null;
                        tasks.Push(new SchemaWalkTask
                        {
                            Kind = "object-tail",
                            Node = record,
                            Path = path,
                            Properties = properties,
                        });
                        if (record.ContainsKey("properties"))
                        {
                            if (properties is not JsonObject propertySchemas)
                            {
                                violations.Add($"{path}.properties must be an object of schemas");
                            }
                            else
                            {
                                var entries = propertySchemas.ToArray();
                                for (var index = entries.Length - 1; index >= 0; index--)
                                {
                                    tasks.Push(Enter(
                                        entries[index].Value,
                                        $"{path}.properties.{entries[index].Key}"));
                                }
                            }
                        }

                        break;
                    }

                case "array":
                    {
                        if (record.TryGetPropertyValue("items", out var items))
                        {
                            tasks.Push(Enter(items, $"{path}.items"));
                        }

                        break;
                    }

                case "string":
                case "number":
                case "integer":
                case "boolean":
                case "null":
                    {
                        var hasEnum = record.TryGetPropertyValue("enum", out var allowed);
                        var enumValid = allowed is JsonArray allowedArray
                            && allowedArray.Count > 0
                            && allowedArray.All(entry => ScalarMatches(type, entry));
                        if (hasEnum && !enumValid)
                        {
                            violations.Add($"{path}.enum must be a non-empty array of {type} values");
                        }

                        if (record.TryGetPropertyValue("const", out var declaredConst))
                        {
                            if (!ScalarMatches(type, declaredConst))
                            {
                                violations.Add($"{path}.const must be a {type} value");
                            }
                            else if (enumValid && !((JsonArray)allowed!).Any(entry => ScalarEquals(entry, declaredConst)))
                            {
                                violations.Add($"{path}.const must be one of {path}.enum when both are declared");
                            }
                        }

                        break;
                    }

                default:
                    throw new InvalidOperationException($"JsonSchemaType '{type}' is unreachable.");
            }
        }
    }

    /// <summary>一个被容器或 oneOf frame 推迟求值的子项。</summary>
    private sealed class ValueChild
    {
        public JsonNode? Node;
        public JsonNode? Value;
        public string Path = "";
    }

    /// <summary>schema-value 校验的显式调用帧。</summary>
    private sealed class ValueFrame
    {
        public JsonNode? Node;
        public JsonNode? Value;
        public string Path = "";
        public bool Catches;
        public string Phase = "start";
        public string? Kind;
        public List<ValueChild> Children = [];
        public int ChildIndex;
        public List<string> Violations = [];
        public List<string> TailViolations = [];
        public int Matches;
    }

    /// <summary>单个合法 schema 节点拥有的通用异常收容诊断。</summary>
    private static List<string> LosslessValueViolation(string path)
        => [$"\"{DiagnosticPath(path)}\" must be a lossless JSON value"];

    /// <summary>标量节点在 primitive type 检查之后的 enum/const 校验。</summary>
    private static List<string> CheckScalarValue(JsonNode? node, JsonNode? value, string path)
    {
        if (HasOwn(node, "enum", out var allowed))
        {
            // 上游 allowed.includes 对非数组抛 TypeError；这里同样抛出，由 frame catch 收容。
            if (allowed is not JsonArray allowedArray)
            {
                throw new InvalidOperationException("enum must be an array.");
            }

            if (!allowedArray.Any(entry => ScalarEquals(entry, value)))
            {
                return [$"\"{DiagnosticPath(path)}\" must be one of {allowedArray.ToJsonString()}"];
            }
        }

        if (HasOwn(node, "const", out var constValue) && !ScalarEquals(value, constValue))
        {
            return [$"\"{DiagnosticPath(path)}\" must be {Stringify(constValue)}"];
        }

        return [];
    }

    /// <summary>用显式 frame 校验一对可信 schema/value，不走 CLR 递归。</summary>
    private static List<string> CheckValue(JsonNode? schema, JsonNode? value, string path)
    {
        var frames = new Stack<ValueFrame>();
        frames.Push(new ValueFrame { Node = schema, Value = value, Path = path });
        List<string>? rootResult = null;

        void Receive(List<string> result)
        {
            if (frames.Count == 0)
            {
                rootResult = result;
                return;
            }

            var parent = frames.Peek();
            if (parent.Kind == "oneOf")
            {
                if (result.Count == 0)
                {
                    parent.Matches++;
                }
            }
            else
            {
                parent.Violations.AddRange(result);
            }
        }

        void Finish(List<string> result)
        {
            frames.Pop();
            Receive(result);
        }

        while (frames.Count > 0)
        {
            var frame = frames.Peek();
            try
            {
                if (frame.Phase == "children")
                {
                    if (frame.ChildIndex < frame.Children.Count)
                    {
                        var child = frame.Children[frame.ChildIndex];
                        frame.ChildIndex++;
                        frames.Push(new ValueFrame { Node = child.Node, Value = child.Value, Path = child.Path });
                        continue;
                    }

                    if (frame.Kind == "oneOf")
                    {
                        Finish(frame.Matches == 1
                            ? []
                            : [$"\"{DiagnosticPath(frame.Path)}\" must match exactly one oneOf branch (matched {frame.Matches})"]);
                        continue;
                    }

                    frame.Violations.AddRange(frame.TailViolations);
                    if (frame.Violations.Count > 0)
                    {
                        Finish(frame.Violations);
                    }
                    else if (frame.Kind == "object")
                    {
                        Finish(IsLosslessJsonValue(frame.Value)
                            ? []
                            : [$"\"{DiagnosticPath(frame.Path)}\" must be a lossless JSON object"]);
                    }
                    else
                    {
                        Finish(IsLosslessJsonValue(frame.Value)
                            ? []
                            : [$"\"{DiagnosticPath(frame.Path)}\" must be a dense lossless JSON array"]);
                    }

                    continue;
                }

                var hasType = HasOwn(frame.Node, "type", out var typeNode);
                // catches 在 type 求值之后才赋值：node 为 null 时 HasOwn 抛错，
                // frame 以 catches=false 被弹到最近的可收容祖先（与上游同序）。
                frame.Catches = !hasType || (KindOf(typeNode) == JsonValueKind.String
                    && typeNode is JsonValue typeValue
                    && typeValue.TryGetValue<string>(out var typeText)
                    && SchemaTypes.Contains(typeText));

                if (HasOwn(frame.Node, "oneOf", out var oneOf))
                {
                    frame.Kind = "oneOf";
                    // 上游 Array.from(oneOf)：数组取元素；null 抛 TypeError；
                    // 其它形状按 array-like 读成空表（matched 0）。
                    frame.Children = oneOf switch
                    {
                        null => throw new InvalidOperationException("oneOf must be an array."),
                        JsonArray branches => branches
                            .Select(branch => new ValueChild { Node = branch, Value = frame.Value, Path = frame.Path })
                            .ToList(),
                        _ => [],
                    };
                    frame.ChildIndex = 0;
                    frame.Matches = 0;
                    frame.Phase = "children";
                    continue;
                }

                if (!hasType)
                {
                    Finish(IsLosslessJsonValue(frame.Value) ? [] : LosslessValueViolation(frame.Path));
                    continue;
                }

                var nodeType = KindOf(typeNode) == JsonValueKind.String
                    && typeNode is JsonValue nodeTypeValue
                    && nodeTypeValue.TryGetValue<string>(out var nodeTypeText)
                    ? nodeTypeText
                    : null;

                switch (nodeType)
                {
                    case "object":
                        {
                            if (frame.Value is not JsonObject record)
                            {
                                Finish([$"\"{DiagnosticPath(frame.Path)}\" must be an object"]);
                                break;
                            }

                            var properties = HasOwn(frame.Node, "properties", out var declaredProperties)
                                ? declaredProperties as JsonObject
                                : null;
                            var frameViolations = new List<string>();
                            if (HasOwn(frame.Node, "required", out var required) && required is JsonArray requiredArray)
                            {
                                foreach (var entry in requiredArray)
                                {
                                    var key = entry is JsonValue keyValue
                                        && KindOf(keyValue) == JsonValueKind.String
                                        && keyValue.TryGetValue<string>(out var text)
                                        ? text
                                        : entry?.ToJsonString() ?? "";
                                    if (!record.ContainsKey(key))
                                    {
                                        frameViolations.Add($"missing required property \"{PropertyPath(frame.Path, key)}\"");
                                    }
                                }
                            }

                            var children = new List<ValueChild>();
                            if (properties is not null)
                            {
                                foreach (var pair in properties)
                                {
                                    if (!record.ContainsKey(pair.Key))
                                    {
                                        continue;
                                    }

                                    children.Add(new ValueChild
                                    {
                                        Node = pair.Value,
                                        Value = record[pair.Key],
                                        Path = PropertyPath(frame.Path, pair.Key),
                                    });
                                }
                            }

                            var tailViolations = new List<string>();
                            if (HasOwn(frame.Node, "additionalProperties", out var additional)
                                && KindOf(additional) == JsonValueKind.False)
                            {
                                foreach (var pair in record)
                                {
                                    if (properties is null || !properties.ContainsKey(pair.Key))
                                    {
                                        tailViolations.Add(
                                            $"\"{PropertyPath(frame.Path, pair.Key)}\" is not a declared property (additionalProperties: false)");
                                    }
                                }
                            }

                            frame.Kind = "object";
                            frame.Children = children;
                            frame.ChildIndex = 0;
                            frame.Violations = frameViolations;
                            frame.TailViolations = tailViolations;
                            frame.Phase = "children";
                            break;
                        }

                    case "array":
                        {
                            if (frame.Value is not JsonArray array)
                            {
                                Finish([$"\"{DiagnosticPath(frame.Path)}\" must be an array"]);
                                break;
                            }

                            var children = new List<ValueChild>();
                            if (HasOwn(frame.Node, "items", out var items))
                            {
                                for (var index = 0; index < array.Count; index++)
                                {
                                    children.Add(new ValueChild
                                    {
                                        Node = items,
                                        Value = array[index],
                                        Path = $"{frame.Path}[{index}]",
                                    });
                                }
                            }

                            frame.Kind = "array";
                            frame.Children = children;
                            frame.ChildIndex = 0;
                            frame.Violations = [];
                            frame.Phase = "children";
                            break;
                        }

                    case "string":
                        Finish(KindOf(frame.Value) == JsonValueKind.String
                            ? CheckScalarValue(frame.Node, frame.Value, frame.Path)
                            : [$"\"{DiagnosticPath(frame.Path)}\" must be a string"]);
                        break;
                    case "number":
                        Finish(KindOf(frame.Value) != JsonValueKind.Number
                            ? [$"\"{DiagnosticPath(frame.Path)}\" must be a number"]
                            : !IsJsonNumber(frame.Value)
                                ? [$"\"{DiagnosticPath(frame.Path)}\" must be a finite JSON number"]
                                : CheckScalarValue(frame.Node, frame.Value, frame.Path));
                        break;
                    case "integer":
                        Finish(!IsJsonNumber(frame.Value)
                            || frame.Value is not JsonValue integerValue
                            || !integerValue.TryGetValue<double>(out var integer)
                            || integer != Math.Truncate(integer)
                            ? [$"\"{DiagnosticPath(frame.Path)}\" must be an integer"]
                            : CheckScalarValue(frame.Node, frame.Value, frame.Path));
                        break;
                    case "boolean":
                        Finish(KindOf(frame.Value) is JsonValueKind.True or JsonValueKind.False
                            ? CheckScalarValue(frame.Node, frame.Value, frame.Path)
                            : [$"\"{DiagnosticPath(frame.Path)}\" must be a boolean"]);
                        break;
                    case "null":
                        Finish(KindOf(frame.Value) == JsonValueKind.Null
                            ? CheckScalarValue(frame.Node, frame.Value, frame.Path)
                            : [$"\"{DiagnosticPath(frame.Path)}\" must be null"]);
                        break;
                    default:
                        throw new InvalidOperationException($"JsonSchemaType '{nodeType}' is unreachable.");
                }
            }
            catch (Exception)
            {
                var failed = frames.Count > 0 ? frames.Pop() : null;
                while (failed is not null && !failed.Catches)
                {
                    failed = frames.Count > 0 ? frames.Pop() : null;
                }

                if (failed is null)
                {
                    throw;
                }

                Receive(LosslessValueViolation(failed.Path));
            }
        }

        return rootResult ?? LosslessValueViolation(path);
    }
}

/// <summary>
/// raw schema 越出受支持子集时抛出；<see cref="Violations"/> 按 walk 顺序列出每一处违规，
/// 对应上游 <c>JsonSchemaError</c>（HarnessError code <c>UNSUPPORTED_SCHEMA</c>）。
/// </summary>
public sealed class JsonSchemaSubsetException : Exception, IRemoteMarkedFailure
{
    /// <summary>创建带全部 violation 的失败。</summary>
    /// <param name="violations">walk 顺序的违规列表。</param>
    public JsonSchemaSubsetException(IReadOnlyList<string> violations)
        : base($"unsupported JSON schema: {string.Join("; ", violations)}")
    {
        Violations = violations;
    }

    /// <summary>walk 顺序的单个违规。</summary>
    public IReadOnlyList<string> Violations { get; }

    string IRemoteMarkedFailure.RemoteCode => "tools/unsupported-schema";

    JsonObject? IRemoteMarkedFailure.RemoteDetails => new()
    {
        ["violations"] = new JsonArray(Violations.Select(violation => JsonValue.Create(violation)).ToArray<JsonNode?>()),
    };
}
