using System.Security.Cryptography;
using Longe.LocalStorage;

namespace Longe.PluginPackages;

/// <summary>包内容摘要工具：把 <see cref="LocalContentSnapshot"/> 的整树 SHA-256 摘要冠以 <c>sha256:</c> 前缀。</summary>
public static class PackageContent
{
    /// <summary>计算包内容的权威 digest（<c>sha256:</c> + snapshot 整树摘要）。</summary>
    /// <param name="snapshot">冻结的内容快照。</param>
    /// <returns><c>sha256:</c> 前缀的 digest 字符串。</returns>
    public static string ComputeDigest(LocalContentSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return "sha256:" + snapshot.Digest;
    }

    /// <summary>
    /// 计算 <c>longe-plugin.json</c> 原始字节的 digest（<c>sha256:</c> + 64 位小写 hex）。
    /// 权威内容 digest 不覆盖清单（不自引用），清单完整性由 lock 里的这一值单独钉住。
    /// </summary>
    /// <param name="manifestBytes">冻结快照中的清单原始字节。</param>
    /// <returns><c>sha256:</c> 前缀的 digest 字符串。</returns>
    public static string ComputeManifestDigest(ReadOnlySpan<byte> manifestBytes)
        => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
}
