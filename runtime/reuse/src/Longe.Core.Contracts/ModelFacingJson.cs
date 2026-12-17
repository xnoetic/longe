using System.Text.Encodings.Web;
using System.Text.Json;

namespace Longe.Core;

/// <summary>模型可见 JSON 文本的渲染策略：上游 <c>JSON.stringify</c> 等价（非 ASCII 原样、无缩进）。</summary>
/// <remarks>
/// <para>
/// 默认的 <see cref="JavaScriptEncoder.Default"/> 会把每个非 ASCII 字符写成 <c>\uXXXX</c>、
/// 把引号写成 <c>\u0022</c>。这些转义一旦落进**载荷文本**（而不是 provider 请求体的编码层），
/// 模型就会读到一串字面转义：中文正文可读性骤降，token 用量接近翻倍，长正文还会更早触发压缩。
/// 上游 dsh 用 <c>JSON.stringify</c> 产出模型面 JSON，非 ASCII 不转义（#1248）。
/// </para>
/// <para>
/// 该策略只用于**模型可见文本**：系统提示里的技能目录、<c>/skill</c> 用户调用注入、
/// <c>skill_get</c>/<c>skill_read</c> 的工具结果，以及 provider 请求里的工具结果正文。
/// 它**不**用于 HTML 或脚本上下文——那边的内联 JSON 必须继续使用默认编码器，
/// 否则 <c>&lt;</c>、<c>&amp;</c> 等字符会逃出标记。持久化事件的 schema 与字节编码也不走这里。
/// </para>
/// </remarks>
public static class ModelFacingJson
{
    /// <summary>模型面序列化选项：非 ASCII 不转义，控制字符与 JSON 语法字符仍然转义。</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 渲染工具结果的模型可见文本：JSON 对象/数组按 <c>JSON.stringify</c> 等价的紧凑形式重排，
    /// 字符串值原样返回（不加引号），缺席值为空串。
    /// </summary>
    /// <remarks>
    /// 入参通常是工具结果里的 <see cref="JsonElement"/>，其原始文本可能是在持久化边界上
    /// 被逐 code unit 转义过的（会话事件编码器把非 ASCII 写成 <c>\uXXXX</c>）。直接把这
    /// 份原始文本交给 provider 会让模型读到字面转义，所以这里重新序列化一次；数字字面量、
    /// 属性顺序与重复键都保持原样，只有空白与非 ASCII 的表示形式被规范化。
    /// </remarks>
    /// <param name="result">工具结果值。</param>
    /// <returns>模型可见文本。</returns>
    public static string RenderToolResult(object? result) => result switch
    {
        null => "",
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? "",
        JsonElement element => JsonSerializer.Serialize(element, Options),
        JsonDocument document => JsonSerializer.Serialize(document.RootElement, Options),
        string text => text,
        { } value => value.ToString() ?? "",
    };
}
