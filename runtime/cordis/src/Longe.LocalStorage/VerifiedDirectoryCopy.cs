using System.Security.Cryptography;
using System.Text;

namespace Longe.LocalStorage;

/// <summary>
/// 受信目录的身份核验与 fail-closed 复制：先把源目录内容折成顺序稳定的 SHA-256
/// digest，与钉住的期望值比对；再在宿主私有目的地逐文件复制并复算副本 digest。
/// 符号链接统一 fail closed（仓库目录里的链接可让写经链接逃逸回受信源）。
/// 复制目标是 owner-only 私有目录，digest 核验与受限构建消费之间没有
/// 非宿主写者可达的路径——没有 staging/发布/替换问题。
/// </summary>
public static class VerifiedDirectoryCopy
{
    /// <summary>折叠目录内容为确定性 digest：相对路径有序，文件按其长度与
    /// 字节流参与。与 <see cref="CopyVerifiedAsync"/> 同一 fail-closed 口径：
    /// 目录里的符号链接（文件或目录项）一律拒绝——受信仓库不允许链接，链接
    /// target 可以让消费端读/写逃逸回非受信路径。</summary>
    /// <returns>目录不存在时返回 null；存在则返回小写十六进制 SHA-256。</returns>
    /// <exception cref="LocalPathSecurityException">目录含符号链接时抛出。</exception>
    public static string? ComputeDigest(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (!Directory.Exists(root)) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var rootFull = Path.GetFullPath(root);
        foreach (var dir in Directory.EnumerateDirectories(rootFull, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal))
        {
            if (File.ResolveLinkTarget(dir, returnFinalTarget: false) is not null)
            {
                throw new LocalPathSecurityException(LocalPathSecurityFailure.ReparsePoint,
                    $"trusted directory contains a symlinked directory: {Path.GetRelativePath(rootFull, dir)}");
            }
        }
        foreach (var path in Directory.EnumerateFiles(rootFull, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(rootFull, path).Replace(Path.DirectorySeparatorChar, '/');
            hash.AppendData(Encoding.UTF8.GetBytes(rel + "\n"));
            var info = new FileInfo(path);
            if (info.LinkTarget is not null)
            {
                throw new LocalPathSecurityException(LocalPathSecurityFailure.ReparsePoint,
                    $"trusted directory contains a symlinked file: {rel}");
            }
            hash.AppendData(BitConverter.GetBytes(info.Length));
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, read);
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>核验源目录 digest 与钉值一致，再逐文件复制到目的地并复算副本
    /// digest。符号链接（文件或目录）一律 fail closed——受信仓库不允许链接，
    /// 重建链接可能让消费端经它逃逸回可写路径。目的地是 owner-only 私有目录；
    /// 已存在时在复制前先按宿主私有树回收（不允许替换式复用）。</summary>
    /// <exception cref="LocalPathSecurityException">digest 不符、含符号链接、
    /// 或复制途中内容漂移（副本 digest ≠ 源 digest）时抛出。</exception>
    public static async Task CopyVerifiedAsync(
        string source, string destination, string expectedDigest, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedDigest);

        if (ComputeDigest(source) is not { } actual
            || !string.Equals(actual, expectedDigest, StringComparison.OrdinalIgnoreCase))
        {
            throw new LocalPathSecurityException(LocalPathSecurityFailure.IdentityChanged,
                $"trusted directory digest mismatch: {source} (expected {expectedDigest})");
        }

        var destFull = Path.GetFullPath(destination);
        if (Directory.Exists(destFull))
        {
            var identity = OwnerOnlyPath.CaptureDirectory(destFull, tightenPermissions: false);
            OwnerOnlyPath.DeletePrivateTree(destFull, identity);
        }
        OwnerOnlyPath.EnsureDirectory(destFull);
        try
        {
            var sourceFull = Path.GetFullPath(source);
            foreach (var dir in Directory.EnumerateDirectories(sourceFull, "*", SearchOption.AllDirectories))
            {
                cancellation.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(sourceFull, dir);
                if (File.ResolveLinkTarget(dir, returnFinalTarget: false) is not null)
                {
                    throw new LocalPathSecurityException(LocalPathSecurityFailure.ReparsePoint,
                        $"trusted directory contains a symlinked directory: {rel}");
                }
                OwnerOnlyPath.EnsureDirectory(Path.Combine(destFull, rel));
            }
            foreach (var file in Directory.EnumerateFiles(sourceFull, "*", SearchOption.AllDirectories))
            {
                cancellation.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(sourceFull, file);
                if (File.ResolveLinkTarget(file, returnFinalTarget: false) is not null)
                {
                    throw new LocalPathSecurityException(LocalPathSecurityFailure.ReparsePoint,
                        $"trusted directory contains a symlinked file: {rel}");
                }
                var destFile = Path.Combine(destFull, rel);
                OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(destFile)!);
                await AtomicFile.WriteAsync(
                    destFile,
                    async (stream, token) =>
                    {
                        await using var input = new FileStream(
                            file, FileMode.Open, FileAccess.Read, FileShare.Read);
                        await input.CopyToAsync(stream, token).ConfigureAwait(false);
                    },
                    AtomicFilePermissions.OwnerOnly,
                    cancellation).ConfigureAwait(false);
            }
        }
        catch
        {
            var identity = OwnerOnlyPath.CaptureDirectory(destFull, tightenPermissions: false);
            OwnerOnlyPath.DeletePrivateTree(destFull, identity);
            throw;
        }

        if (ComputeDigest(destFull) is not { } copyDigest
            || !string.Equals(copyDigest, expectedDigest, StringComparison.OrdinalIgnoreCase))
        {
            var identity = OwnerOnlyPath.CaptureDirectory(destFull, tightenPermissions: false);
            OwnerOnlyPath.DeletePrivateTree(destFull, identity);
            throw new LocalPathSecurityException(LocalPathSecurityFailure.IdentityChanged,
                $"trusted directory mutated during copy: {destination} (copy digest != verified digest)");
        }
    }
}
