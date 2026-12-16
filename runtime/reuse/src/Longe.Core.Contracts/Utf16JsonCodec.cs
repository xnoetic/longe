using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Longe.Core;

/// <summary>内建 typed JSON 边界的无损 codec；读写分别配置，保持 JSON 容器深度与 sourcegen 校验。</summary>
public sealed class Utf16JsonCodec<T>
{
    private readonly JsonTypeInfo<T> _reader;
    private readonly JsonTypeInfo<T> _writer;
    private readonly int _maxDepth;

    internal Utf16JsonCodec(JsonTypeInfo<T> source, JsonTypeInfo<T> reader, JsonTypeInfo<T> writer)
    {
        SourceTypeInfo = source;
        _reader = reader;
        _writer = writer;
        _maxDepth = source.Options.MaxDepth == 0 ? 64 : source.Options.MaxDepth;
    }

    /// <summary>建立此 codec 时的源 metadata；自定义字段映射应放在其 resolver 中。</summary>
    public JsonTypeInfo<T> SourceTypeInfo { get; }

    /// <summary>生成独立 JSON 快照，在返回或落盘前按原始配置验证累计容器深度。</summary>
    public JsonElement Serialize(T value)
    {
        var result = JsonSerializer.SerializeToElement(value, _writer);
        Utf16Json.ValidateDepth(result, _maxDepth);
        return result;
    }

    /// <summary>生成可直接落盘的 UTF-8 JSON；孤立 surrogate 表示为 ASCII 转义。</summary>
    public byte[] SerializeToUtf8Bytes(T value) => JsonMarshal.GetRawUtf8Value(Serialize(value)).ToArray();

    /// <summary>从不可变 JSON 读取独立值，保留每个 UTF-16 code unit。</summary>
    public T? Deserialize(JsonElement value) => value.Deserialize(_reader);

    /// <summary>从 UTF-8 JSON 读取独立值，并执行源 metadata 的字段与深度校验。</summary>
    public T? Deserialize(ReadOnlySpan<byte> value) => JsonSerializer.Deserialize(value, _reader);
}
