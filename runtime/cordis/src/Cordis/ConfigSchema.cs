namespace Cordis;

/// <summary>
/// 为 config 属性声明 Schemastery 节点（上游 <c>Schema</c> 的单节点形状，子节点内联在
/// <c>dict</c>/<c>inner</c>/<c>list</c>/<c>sKey</c> 里，而不是 <c>toJSON()</c> 的 uid 引用）。
/// settings 表单投影从 CLR 类型反射 schema；自由形状 JSON（<c>JsonElement</c> 等）反射不出结构，
/// 声明后以此节点替代反射结果，浏览器据此解析设置路径、校验取值。
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ConfigSchemaAttribute(string schema) : Attribute
{
    /// <summary>嵌套形状的 Schemastery 节点 JSON 文本。</summary>
    public string Schema { get; } = schema;
}
