namespace Longe.OfficeToPdf;

/// <summary>
/// libreoffice-kit 转换器配置（上游 <c>ConverterOptions</c>）。引擎侧的超时、
/// 输入/输出与字体预算；队列侧预算在 <see cref="OfficeToPdfOptions"/>。
/// </summary>
public sealed record OfficeConverterOptions(
    TimeSpan Timeout,
    long MaxInputBytes,
    long MaxOutputBytes,
    int MaxImageResolution,
    int MaxArchiveEntries,
    long MaxUncompressedBytes,
    int MaxFontFiles,
    long MaxFontFileBytes,
    long MaxLoadedFontBytes,
    IReadOnlyList<string>? FontDirectories,
    IReadOnlyList<IReadOnlyList<string>>? FontFallbacks);

/// <summary>引擎渲染结果（上游 <c>converter.render</c> 的返回）。</summary>
/// <param name="MissingFonts">渲染时缺失的字体族。</param>
public sealed record OfficeRenderResult(IReadOnlyList<string> MissingFonts);

/// <summary>
/// 引擎层失败（上游 kit 抛出的 <c>{code}</c> 对象）：<see cref="Code"/> 取
/// libreoffice-kit 的词表，provider 把它映射为 <see cref="OfficeToPdfException"/>。
/// </summary>
public sealed class OfficeConverterException : Exception
{
    /// <summary>创建引擎失败。</summary>
    public OfficeConverterException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        Code = code;
    }

    /// <summary>kit 失败码。</summary>
    public string Code { get; }
}

/// <summary>
/// 一个已启动的转换引擎槽位（上游 <c>Converter</c>）：把磁盘上的 Office 文件
/// 渲染成磁盘上的 PDF，返回缺失字体清单。
/// </summary>
public interface IOfficeConverter : IAsyncDisposable
{
    /// <summary>把 <paramref name="inputPath"/> 渲染到 <paramref name="outputPath"/>。</summary>
    ValueTask<OfficeRenderResult> RenderAsync(string inputPath, string outputPath, CancellationToken cancellation);
}
