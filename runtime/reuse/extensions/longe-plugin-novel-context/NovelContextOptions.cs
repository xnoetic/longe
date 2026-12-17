using System.Security.Cryptography;
using System.Text;

namespace LongePlugins.NovelContext;

/// <summary>novel-context 插件配置。</summary>
public sealed class NovelContextOptions
{
    /// <summary>提取器使用的 provider route（如 <c>deepseek</c>）；为空即“未配置”，派生一律显示不可用。</summary>
    public string? ExtractorProvider { get; init; }

    /// <summary>提取器使用的 model id（必须与 provider 一起配置）；为空即“未配置”。</summary>
    public string? ExtractorModel { get; init; }

    /// <summary>提取 schema 版本（进派生版本与索引 namespace；改解析规则时递增）。</summary>
    public int ExtractorSchemaVersion { get; init; } = 1;

    /// <summary>单次提取请求的输出 token 上限。</summary>
    public int MaxOutputTokens { get; init; } = 2048;

    /// <summary>送入提取器的单块文本字符上限（超出截断并在结果里标注）。</summary>
    public int MaxBlockCharacters { get; init; } = 4000;

    /// <summary>单次提取最多送入的块数。</summary>
    public int MaxInputBlocks { get; init; } = 24;

    /// <summary>正文保存后的合并窗口（毫秒）：同一文档的连续提交合并成一次派生。</summary>
    public int DebounceMilliseconds { get; init; } = 250;

    /// <summary>上下文编译的单条证据字符上限（超出标注 Truncated，不静默冒充全文）。</summary>
    public int MaxEvidenceCharacters { get; init; } = 4000;

    /// <summary>校验配置取值范围。</summary>
    /// <exception cref="ArgumentException">配置非法。</exception>
    public void Validate()
    {
        if (MaxOutputTokens is < 64 or > 32768)
        {
            throw new ArgumentException("MaxOutputTokens 必须为 64–32768", nameof(NovelContextOptions));
        }

        if (MaxBlockCharacters is < 256 or > 200_000)
        {
            throw new ArgumentException("MaxBlockCharacters 必须为 256–200000", nameof(NovelContextOptions));
        }

        if (MaxInputBlocks is < 1 or > 500)
        {
            throw new ArgumentException("MaxInputBlocks 必须为 1–500", nameof(NovelContextOptions));
        }

        if (DebounceMilliseconds is < 0 or > 60_000)
        {
            throw new ArgumentException("DebounceMilliseconds 必须为 0–60000", nameof(NovelContextOptions));
        }

        if (MaxEvidenceCharacters is < 256 or > 200_000)
        {
            throw new ArgumentException("MaxEvidenceCharacters 必须为 256–200000", nameof(NovelContextOptions));
        }

        if (string.IsNullOrWhiteSpace(ExtractorProvider) != string.IsNullOrWhiteSpace(ExtractorModel))
        {
            // 只配一半是配置错误，不能当作“已配置”去猜另一个维度。
            throw new ArgumentException("ExtractorProvider 与 ExtractorModel 必须同时配置或同时留空", nameof(NovelContextOptions));
        }
    }
}

/// <summary>上下文/派生共用的规范化哈希（与 core 的口径一致：SHA-256 小写十六进制）。</summary>
internal static class ContextHash
{
    internal static string Text(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string Sequence(params string?[] parts)
        => Text(string.Join('\u001f', parts));
}
