namespace Longe.OfficeToPdf;

/// <summary>
/// 转换优先级（上游 <c>OfficeToPdfPriority</c>）：前台预览与显式 QA 优先于投机性
/// 后台转换。
/// </summary>
public enum OfficeToPdfPriority
{
    /// <summary>用户可见的预览请求。</summary>
    Foreground,
    /// <summary>可被取消/驱逐的投机工作。</summary>
    Background,
}

/// <summary>
/// 上游 <c>OfficeToPdfRequest.source.read</c> 的返回：读到的字节与实际读取版本。
/// </summary>
/// <param name="Bytes">调用方独立拥有的源字节。</param>
/// <param name="Version">本次读取观察到的版本；与授权版本不一致会拒绝转换。</param>
public sealed record OfficeSourceRead(byte[] Bytes, string Version);

/// <summary>
/// 已授权源的元数据与延迟有界读取（上游 <c>OfficeToPdfRequest.source</c>）。
/// 队列只先接纳元数据；<see cref="Read"/> 在获得保留容量后才被调用——不要在
/// 排队请求里提前把源字节装进内存。
/// </summary>
/// <param name="Key">授权域 + 执行世界 + 规范路径的编码（消费者生成，不透明）。</param>
/// <param name="Version">授权时观察到的源版本。</param>
/// <param name="Bytes">授权时的 stat 大小；缺席表示保留整个输入上限。</param>
/// <param name="Read">延迟读取：最多读 <c>maxBytes</c> 再加一个溢出哨兵字节。</param>
public sealed record OfficeToPdfSource(
    string Key,
    string Version,
    long? Bytes,
    Func<CancellationToken, long, ValueTask<OfficeSourceRead>> Read);

/// <summary>一次已接纳转换的请求（上游 <c>OfficeToPdfRequest</c>）。</summary>
/// <param name="Extension">doc / docx / xls / xlsx / ppt / pptx 之一（小写，无点）。</param>
public sealed record OfficeToPdfRequest(string Extension, OfficeToPdfPriority Priority, OfficeToPdfSource Source);

/// <summary>成功转换的 caller-owned 结果（上游 <c>OfficeToPdfResult</c>）。</summary>
/// <param name="Pdf">完整 PDF 字节，provider 释放后仍有效。</param>
/// <param name="MissingFonts">本次转换缺失的 OOXML 字体族；二进制 Office 格式恒为空表。</param>
/// <param name="CacheKey">generation + 内容摘要的内容寻址键；消费者不得解析。</param>
/// <param name="Generation">产生该结果的 provider 生命周期。</param>
public sealed record OfficeToPdfResult(
    byte[] Pdf,
    IReadOnlyList<string> MissingFonts,
    string CacheKey,
    string Generation);

/// <summary>
/// Office→PDF 转换服务契约（上游 <c>OfficeToPdf</c> service definition）。
/// </summary>
public interface IOfficeToPdf
{
    /// <summary>本次 provider 生命周期：引擎、字体或转换配置替换时变化（上游 randomUUID）。</summary>
    string Generation { get; }

    /// <summary>
    /// 上游 <c>convert(request, signal)</c>：不改源、不写 Session 事件的 Office→PDF 转换；
    /// 调用方取消与 provider 释放都会中止在飞工作。
    /// </summary>
    ValueTask<OfficeToPdfResult> ConvertAsync(OfficeToPdfRequest request, CancellationToken cancellation);

    /// <summary>
    /// 上游 <c>render</c> 的 remote 生命周期外壳：把请求 ct 与 provider 寿命合并成
    /// linked signal，并把在飞请求纳入 provider 释放时的 allSettled 等待。
    /// </summary>
    ValueTask<T> TrackRemoteAsync<T>(Func<CancellationToken, ValueTask<T>> body, CancellationToken cancellation);
}
