namespace Longe.OfficeToPdf;

/// <summary>
/// 可分类的 Office→PDF 转换失败（上游 <c>OfficeToPdfError</c>）：
/// <see cref="Code"/> 是面向转换消费者的稳定类别，引擎/文件系统细节留在
/// <see cref="Exception.InnerException"/>，不外泄。
/// </summary>
public sealed class OfficeToPdfException : Exception
{
    /// <summary>创建一个分类失败。</summary>
    public OfficeToPdfException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        Code = code;
    }

    /// <summary>面向消费者的失败类别（取值见 <see cref="OfficeToPdfErrorCodes"/>）。</summary>
    public string Code { get; }
}

/// <summary>
/// 上游 <c>OfficeToPdfErrorCode</c> 词表：input-too-large / output-too-large /
/// invalid-document / unsupported-format / invalid-output / timeout / unavailable /
/// failed / busy / source-changed。
/// </summary>
public static class OfficeToPdfErrorCodes
{
    /// <summary>源或已保留读容量超限。</summary>
    public const string InputTooLarge = "input-too-large";
    /// <summary>转换产物 PDF 超过 maxOutputBytes。</summary>
    public const string OutputTooLarge = "output-too-large";
    /// <summary>源文档无法被引擎解析。</summary>
    public const string InvalidDocument = "invalid-document";
    /// <summary>扩展名不在 doc/docx/xls/xlsx/ppt/pptx 之内。</summary>
    public const string UnsupportedFormat = "unsupported-format";
    /// <summary>引擎产物不是完整可读的 PDF。</summary>
    public const string InvalidOutput = "invalid-output";
    /// <summary>引擎超时。</summary>
    public const string Timeout = "timeout";
    /// <summary>转换器不可用或 provider 已释放。</summary>
    public const string Unavailable = "unavailable";
    /// <summary>未分类的引擎失败。</summary>
    public const string Failed = "failed";
    /// <summary>队列接纳上限已满。</summary>
    public const string Busy = "busy";
    /// <summary>源在授权与读取之间发生了变化。</summary>
    public const string SourceChanged = "source-changed";
}
