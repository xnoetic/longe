namespace Longe.OfficeToPdf;

/// <summary>
/// provider 并发、缓存与引擎预算（上游 <c>Config</c> 的部署默认值逐项对齐）。
/// 属性保持可写：组合 YAML 的 <c>config:</c> 段由 YamlDotNet 反序列化进本类型。
/// </summary>
public sealed class OfficeToPdfOptions
{
    /// <summary>同时进行的转换数上限；排队调用方仍可被取消。</summary>
    public int MaxConcurrentConversions { get; set; } = 2;
    /// <summary>仅持元数据、等待源接纳的 job 上限。</summary>
    public int MaxQueuedJobs { get; set; } = 8;
    /// <summary>未完成的转换 reader 上限。</summary>
    public int MaxReaders { get; set; } = 32;
    /// <summary>已接纳源读取与转换的保留字节总量上限。</summary>
    public long MaxSourceBytes { get; set; } = 104857600;
    /// <summary>并发后台 job 上限；0 表示拒绝一切投机工作。</summary>
    public int MaxBackgroundConversions { get; set; } = 1;
    /// <summary>保留的内容寻址 PDF 份数上限。</summary>
    public int MaxCachedEntries { get; set; } = 8;
    /// <summary>保留 PDF 字节总量上限。</summary>
    public long MaxCachedBytes { get; set; } = 134217728;
    /// <summary>保留的「源版本 → 缓存内容」别名上限。</summary>
    public int MaxSourceEntries { get; set; } = 64;
    /// <summary>单次转换截止时长（毫秒），不含队列等待。</summary>
    public int TimeoutMs { get; set; } = 60_000;
    /// <summary>已授权源字节上限。</summary>
    public long MaxInputBytes { get; set; } = 50L * 1024 * 1024;
    /// <summary>完整 PDF 字节上限。</summary>
    public long MaxOutputBytes { get; set; } = 100L * 1024 * 1024;
    /// <summary>导出位图 DPI 上限。</summary>
    public int MaxImageResolution { get; set; } = 192;
    /// <summary>OOXML ZIP 条目上限。</summary>
    public int MaxArchiveEntries { get; set; } = 10_000;
    /// <summary>OOXML 声明解压字节总量上限。</summary>
    public long MaxUncompressedBytes { get; set; } = 250L * 1024 * 1024;
    /// <summary>绝对字体根目录；缺省用引擎平台默认。</summary>
    public List<string>? FontDirectories { get; set; }
    /// <summary>有序的字体族偏好分组；缺省保留引擎默认。</summary>
    public List<List<string>>? FontFallbacks { get; set; }
    /// <summary>每个转换器索引的物理字体文件上限。</summary>
    public int MaxFontFiles { get; set; } = 20_000;
    /// <summary>单字体文件字节上限。</summary>
    public long MaxFontFileBytes { get; set; } = 256L * 1024 * 1024;
    /// <summary>单次转换可装载的原始字体字节上限。</summary>
    public long MaxLoadedFontBytes { get; set; } = 512L * 1024 * 1024;
    /// <summary>宿主显式传入的私有临时根绝对路径；不得为空、空白或相对路径，不回退环境变量或主目录（#122）。</summary>
    public string? ScratchBaseDirectory { get; set; }

    /// <summary>
    /// 上游 <c>Config()</c> 的 schemastery 边界 + ctor 的两条结构性校验：
    /// 数值字段是自然数下限，fontDirectories 非空且绝对，fontFallbacks
    /// 每组至少两个非空白名，maxSourceBytes 不小于 maxInputBytes。
    /// </summary>
    internal void Validate()
    {
        if (MaxConcurrentConversions < 1)
        {
            throw new ArgumentException("maxConcurrentConversions must be at least 1.", nameof(MaxConcurrentConversions));
        }

        if (MaxQueuedJobs < 1)
        {
            throw new ArgumentException("maxQueuedJobs must be at least 1.", nameof(MaxQueuedJobs));
        }

        if (MaxReaders < 1)
        {
            throw new ArgumentException("maxReaders must be at least 1.", nameof(MaxReaders));
        }

        if (MaxSourceBytes < 1)
        {
            throw new ArgumentException("maxSourceBytes must be at least 1.", nameof(MaxSourceBytes));
        }

        if (MaxBackgroundConversions < 0)
        {
            throw new ArgumentException("maxBackgroundConversions must be at least 0.", nameof(MaxBackgroundConversions));
        }

        if (MaxCachedEntries < 1)
        {
            throw new ArgumentException("maxCachedEntries must be at least 1.", nameof(MaxCachedEntries));
        }

        if (MaxCachedBytes < 1)
        {
            throw new ArgumentException("maxCachedBytes must be at least 1.", nameof(MaxCachedBytes));
        }

        if (MaxSourceEntries < 1)
        {
            throw new ArgumentException("maxSourceEntries must be at least 1.", nameof(MaxSourceEntries));
        }

        if (TimeoutMs < 1)
        {
            throw new ArgumentException("timeoutMs must be at least 1.", nameof(TimeoutMs));
        }

        if (MaxInputBytes < 1)
        {
            throw new ArgumentException("maxInputBytes must be at least 1.", nameof(MaxInputBytes));
        }

        if (MaxOutputBytes < 1)
        {
            throw new ArgumentException("maxOutputBytes must be at least 1.", nameof(MaxOutputBytes));
        }

        if (MaxImageResolution < 1)
        {
            throw new ArgumentException("maxImageResolution must be at least 1.", nameof(MaxImageResolution));
        }

        if (MaxArchiveEntries < 1)
        {
            throw new ArgumentException("maxArchiveEntries must be at least 1.", nameof(MaxArchiveEntries));
        }

        if (MaxUncompressedBytes < 1)
        {
            throw new ArgumentException("maxUncompressedBytes must be at least 1.", nameof(MaxUncompressedBytes));
        }

        if (MaxFontFiles < 1)
        {
            throw new ArgumentException("maxFontFiles must be at least 1.", nameof(MaxFontFiles));
        }

        if (MaxFontFileBytes < 1)
        {
            throw new ArgumentException("maxFontFileBytes must be at least 1.", nameof(MaxFontFileBytes));
        }

        if (MaxLoadedFontBytes < 1)
        {
            throw new ArgumentException("maxLoadedFontBytes must be at least 1.", nameof(MaxLoadedFontBytes));
        }

        if (FontDirectories is { } directories)
        {
            // 上游 z.array(z.string().min(1)) + ctor 的 isAbsolute 检查。
            if (directories.Any(path => path.Length == 0))
            {
                throw new ArgumentException("fontDirectories must not contain empty paths.", nameof(FontDirectories));
            }

            if (directories.Any(path => !Path.IsPathFullyQualified(path)))
            {
                throw new ArgumentException("fontDirectories must contain absolute paths.", nameof(FontDirectories));
            }
        }

        if (FontFallbacks is { } fallbacks)
        {
            // 上游 z.array(z.array(z.string().pattern(/\S/)).min(2))：每组 ≥2 个含非空白字符的名字。
            if (fallbacks.Any(group => group.Count < 2
                || group.Any(name => !name.Any(character => !char.IsWhiteSpace(character)))))
            {
                throw new ArgumentException(
                    "fontFallbacks must contain groups of at least two non-blank family names.",
                    nameof(FontFallbacks));
            }
        }

        if (MaxSourceBytes < MaxInputBytes)
        {
            throw new ArgumentException("maxSourceBytes must be at least maxInputBytes.", nameof(MaxSourceBytes));
        }
    }

    /// <summary>切出交给引擎的部分（上游 ctor 的 options 组装）。</summary>
    internal OfficeConverterOptions ToConverterOptions() => new(
        TimeSpan.FromMilliseconds(TimeoutMs),
        MaxInputBytes,
        MaxOutputBytes,
        MaxImageResolution,
        MaxArchiveEntries,
        MaxUncompressedBytes,
        MaxFontFiles,
        MaxFontFileBytes,
        MaxLoadedFontBytes,
        FontDirectories,
        FontFallbacks);
}
