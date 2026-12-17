using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Novel.Core;

namespace Longe.Novel.Production;

/// <summary>一次受控生成请求（引擎在 effect sandwich 内调用）。</summary>
/// <param name="MemoKey">结果 memo 键（同批次内唯一，如 <c>plan:ch3</c>）。</param>
/// <param name="SystemPrompt">系统提示。</param>
/// <param name="UserPrompt">用户提示（含上下文包内容）。</param>
/// <param name="MaxOutputTokens">输出 token 上限。</param>
public sealed record NovelGenerationRequest(
    string MemoKey,
    string SystemPrompt,
    string UserPrompt,
    int? MaxOutputTokens = null);

/// <summary>
/// 生成模型缝：provider 侧由 <c>Longe.Llm.ILlmClient</c> 适配；测试用确定性脚本实现。
/// 服务缺席（null）即不可用——由 <see cref="NovelModelStatus"/> 如实呈现。
/// </summary>
public interface INovelGenerationModel
{
    /// <summary>执行一次生成并返回原始文本（JSON 信封由调用方解析）。</summary>
    ValueTask<string> GenerateAsync(NovelGenerationRequest request, CancellationToken cancellation = default);
}

/// <summary>概念候选的结构化信封（模型输出约定；解析失败按无效输出处理，不伪装成功）。</summary>
public sealed record ConceptEnvelope(
    string Title,
    string StoryPromise,
    string Protagonist,
    string DesireGap,
    string CoreConflict,
    string SustainMechanism,
    IReadOnlyList<string> MinimalWorldRules,
    IReadOnlyList<string> FirstThreeChapters,
    string OpeningSample,
    IReadOnlyList<string> LongTermRisks,
    string Rationale);

/// <summary>章节正文产出的结构化信封。</summary>
public sealed record ChapterDraftEnvelope(
    string Title,
    string BodyMarkdown,
    IReadOnlyList<string> PlotChanges,
    IReadOnlyList<string> CharacterChanges,
    IReadOnlyList<string> CoverageGaps,
    string? NextChapterPlan);

/// <summary>结构化信封解析工具（宽容缺失字段与字段形状、拒绝非 JSON 与截断输入）。</summary>
/// <remarks>
/// <para>
/// **读取宽容、写出不变。** 真实模型（DeepSeek 一类）同一份提示两次调用的字段形状会漂移：
/// 字符串列表字段有时给单个字符串、有时给对象数组；字符串字段有时给对象。严格解析会把这些
/// 都判成“不可解析”，于是开书、起草、章纲、审校在真实供应商上每次都会失败。这里把
/// <see cref="string"/> 与 <see cref="IReadOnlyList{T}"/>（<c>T = string</c>）的**读取**放宽，
/// 写出一律走标准 JSON 形状（与放宽前逐字节一致，memo/指纹/幂等不受影响）。
/// </para>
/// <para>
/// 宽容只覆盖形状，不覆盖“是不是 JSON”：非 JSON、截断的 JSON、缺必填字段仍然返回 null，
/// 由调用方按“无效输出”记录——绝不把失败宽容成成功。
/// </para>
/// <para>
/// <b>展平规则（<see cref="Flatten"/>，确定且保留全部叶子内容）：</b>
/// <list type="bullet">
/// <item>字符串取原文（不做 trim、不改写）；数字与布尔取 JSON 字面文本（<c>12</c>、<c>true</c>）；</item>
/// <item>数组：逐元素展平后用 <c>、</c> 连接（每个元素都占一个位置，空数组为空文本）；</item>
/// <item>对象：逐属性展平成 <c>键：值</c>（键序即出现顺序），再用 <c>；</c> 连接（空对象为空文本）；</item>
/// <item>null 为空文本。</item>
/// </list>
/// 因此展平只会引入分隔符 <c>、</c>／<c>；</c>／<c>：</c> 与原文里已存在的键名，
/// 不新造内容，也不丢掉任何叶子值（叶子值作为片段按原顺序出现在结果里）。
/// </para>
/// <para>
/// <b>字符串列表字段的读取规则：</b>字符串数组逐项保留（含空串，与放宽前完全一致）；
/// 单个字符串（非空白）成一项、空白串成空列表；数组里每个元素展平成一项
/// （数字/布尔取字面文本，对象/嵌套数组展成一条文本）；
/// 顶层给对象/数字/布尔时展平成一项（展平结果为空则为空列表）。
/// </para>
/// <para>
/// <b>字符串字段的读取规则：</b>字符串原样保留；数字/布尔取字面文本；对象/数组按同一展平规则变成文本。
/// </para>
/// </remarks>
public static class NovelEnvelopeJson
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new LenientStringConverter());
        options.Converters.Add(new LenientStringListConverter());
        return options;
    }

    /// <summary>
    /// 把任意 JSON 值按类注释里的展平规则渲染成一条可读文本；字符串原样返回。
    /// </summary>
    /// <param name="value">已解析的 JSON 值。</param>
    public static string Flatten(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            JsonValueKind.Array => string.Join(
                "、", value.EnumerateArray().Select(Flatten)),
            JsonValueKind.Object => string.Join(
                "；",
                value.EnumerateObject()
                    .Select(property => $"{property.Name}：{Flatten(property.Value)}")),
            _ => string.Empty,
        };

    /// <summary>
    /// 解析 JSON 数组信封（概念列表等）；输入非法返回 null，不抛异常。
    /// 输入先经 <see cref="NovelPayload.Extract"/>：整段被一层代码围栏包住时按围栏内载荷解析。
    /// </summary>
    /// <remarks>
    /// 根是对象且**恰好一个**属性的值是数组时，按那个数组解析（模型常把列表包进
    /// <c>{ "concepts": [...] }</c>）；零个或多个数组属性时维持失败，不去猜哪一个才是列表。
    /// </remarks>
    public static IReadOnlyList<T>? TryParseArray<T>(string json)
    {
        var payload = NovelPayload.Extract(json);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                JsonElement? only = null;
                var arrays = 0;
                foreach (var property in root.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    arrays++;
                    only = property.Value;
                }

                if (arrays != 1 || only is null)
                {
                    return null;
                }

                root = only.Value;
            }

            if (root.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<IReadOnlyList<T>>(root.GetRawText(), Options);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 解析单个对象信封；输入非法返回 null。输入先经 <see cref="NovelPayload.Extract"/>：
    /// 整段被一层代码围栏包住时按围栏内载荷解析（围栏是排版，不是信封内容）。
    /// </summary>
    public static T? TryParse<T>(string json)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(NovelPayload.Extract(json), Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>序列化为规范化 JSON 字符串（memo 存储用）。</summary>
    public static string Serialize<T>(T value)
        => JsonSerializer.Serialize(value, Options);

    /// <summary>
    /// 把 JSON 文本规范化为紧凑形式（令牌与键顺序不变，仅去空白）；输入不可解析时返回去空白的载荷文本。
    /// </summary>
    /// <remarks>
    /// 用于给“模型原始结果”算稳定指纹：同一结果带不带一层外围代码围栏、空白怎么排，
    /// 都不改变关卡身份（<see cref="NovelPayload.Extract"/> 先剥围栏，再做紧凑规范化）。
    /// </remarks>
    public static string Canonicalize(string json)
    {
        var payload = NovelPayload.Extract(json);
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(payload);
            return node is null ? payload : node.ToJsonString(Options);
        }
        catch (System.Text.Json.JsonException)
        {
            return payload;
        }
    }

    /// <summary>把任意对象序列化为 detached JsonElement。</summary>
    public static JsonElement ToElement<T>(T value)
        => JsonSerializer.SerializeToElement(value, Options);

    /// <summary>
    /// 字符串字段的宽容读取：字符串原样、数字/布尔取字面文本、对象/数组按 <see cref="Flatten"/> 展平。
    /// 写出走标准字符串形状，与放宽前逐字节一致。
    /// </summary>
    private sealed class LenientStringConverter : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return reader.GetString() ?? string.Empty;
            }

            using var document = JsonDocument.ParseValue(ref reader);
            return Flatten(document.RootElement);
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WriteStringValue(value);
    }

    /// <summary>
    /// 字符串列表字段的宽容读取（规则见 <see cref="NovelEnvelopeJson"/> 类注释）；
    /// 写出走标准字符串数组形状，与放宽前逐字节一致。
    /// </summary>
    private sealed class LenientStringListConverter : JsonConverter<IReadOnlyList<string>>
    {
        public override IReadOnlyList<string> Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                var single = reader.GetString() ?? string.Empty;
                return string.IsNullOrWhiteSpace(single) ? [] : [single];
            }

            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                return root.EnumerateArray().Select(Flatten).ToArray();
            }

            var text = Flatten(root);
            return text.Length == 0 ? [] : [text];
        }

        public override void Write(
            Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var item in value)
            {
                writer.WriteStringValue(item);
            }

            writer.WriteEndArray();
        }
    }
}
