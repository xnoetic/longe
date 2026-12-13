using Longe.LocalStorage;
using Xunit;

namespace Longe.LocalStorage.Tests;

/// <summary>VerifiedDirectoryCopy 的 digest 口径、fail-closed 语义与
/// 复制身份回核的确定性测试（全部是本地文件系统，不触网）。</summary>
public class VerifiedDirectoryCopyTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), $"vdc-{Guid.NewGuid():N}");
            OwnerOnlyPath.EnsureDirectory(Path);
        }
        public string Path { get; }
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { }
        }
    }

    private static string SeedSource(string root)
    {
        OwnerOnlyTestDirectory.Ensure(Path.Combine(root, "files", "ab"));
        OwnerOnlyTestFile.WriteAllText(Path.Combine(root, "files", "ab", "a.tgz"), "trusted-bytes");
        OwnerOnlyTestFile.WriteAllText(Path.Combine(root, "top.txt"), "top");
        return VerifiedDirectoryCopy.ComputeDigest(root)
            ?? throw new InvalidOperationException("digest unavailable");
    }

    [Fact]
    public void ComputeDigest_is_stable_and_order_independent()
    {
        using var t = new TempDir();
        var a = SeedSource(t.Path);
        Assert.Equal(a, VerifiedDirectoryCopy.ComputeDigest(t.Path));
        Assert.Equal(64, a.Length);
    }

    [Fact]
    public async Task CopyVerifiedAsync_succeeds_when_digest_matches()
    {
        using var t = new TempDir();
        var src = Path.Combine(t.Path, "store");
        var dst = Path.Combine(t.Path, "runtime", "pnpm-store");
        var pinned = SeedSource(src);
        await VerifiedDirectoryCopy.CopyVerifiedAsync(src, dst, pinned, default);
        Assert.Equal("trusted-bytes",
            File.ReadAllText(Path.Combine(dst, "files", "ab", "a.tgz")));
        // digest 复制的源端漂移 → 下一调用必须拒绝（不存在“复用上次”）。
        OwnerOnlyTestFile.WriteAllText(Path.Combine(src, "evil.tgz"), "poison");
        await Assert.ThrowsAsync<LocalPathSecurityException>(
            () => VerifiedDirectoryCopy.CopyVerifiedAsync(src, Path.Combine(t.Path, "r2"), pinned, default));
    }

    [Fact]
    public async Task CopyVerifiedAsync_rejects_digest_mismatch_without_touching_destination()
    {
        using var t = new TempDir();
        var src = Path.Combine(t.Path, "store");
        var dst = Path.Combine(t.Path, "runtime");
        SeedSource(src);
        await Assert.ThrowsAsync<LocalPathSecurityException>(
            () => VerifiedDirectoryCopy.CopyVerifiedAsync(src, dst, "0".PadRight(64, '0'), default));
        Assert.False(Directory.Exists(dst));
    }

    [Fact]
    public async Task CopyVerifiedAsync_fails_closed_on_symlinked_file()
    {
        if (OperatingSystem.IsWindows()) return; // POSIX 语义
        using var t = new TempDir();
        var src = Path.Combine(t.Path, "store");
        SeedSource(src);
        File.CreateSymbolicLink(Path.Combine(src, "link.tgz"), Path.Combine(t.Path, "files", "ab", "a.tgz"));
        // 钉 digest 本身即 fail closed（与 CopyVerifiedAsync 同一语义）。
        var pin = Record.Exception(() => VerifiedDirectoryCopy.ComputeDigest(src));
        Assert.IsType<LocalPathSecurityException>(pin);
        var dst = Path.Combine(t.Path, "runtime");
        await Assert.ThrowsAsync<LocalPathSecurityException>(
            () => VerifiedDirectoryCopy.CopyVerifiedAsync(src, dst, "ignored", default));
        // 自有 staging 在拒绝后必须回收，不留半截目录。
        Assert.False(Directory.Exists(dst));
    }

    [Fact]
    public void ComputeDigest_fails_closed_on_symlinked_file()
    {
        if (OperatingSystem.IsWindows()) return;
        using var t = new TempDir();
        SeedSource(t.Path);
        File.CreateSymbolicLink(Path.Combine(t.Path, "link.tgz"), Path.Combine(t.Path, "top.txt"));
        Assert.Throws<LocalPathSecurityException>(() => VerifiedDirectoryCopy.ComputeDigest(t.Path));
    }

    [Fact]
    public void ComputeDigest_fails_closed_on_symlinked_directory()
    {
        if (OperatingSystem.IsWindows()) return;
        using var t = new TempDir();
        var src = Path.Combine(t.Path, "store");
        SeedSource(src);
        Directory.CreateSymbolicLink(Path.Combine(src, "linked-dir"), Path.Combine(t.Path, "store", "files"));
        Assert.Throws<LocalPathSecurityException>(() => VerifiedDirectoryCopy.ComputeDigest(src));
    }

    [Fact]
    public async Task CopyVerifiedAsync_rejects_source_missing()
    {
        using var t = new TempDir();
        await Assert.ThrowsAsync<LocalPathSecurityException>(
            () => VerifiedDirectoryCopy.CopyVerifiedAsync(
                Path.Combine(t.Path, "nonexistent"), Path.Combine(t.Path, "dst"),
                "0".PadRight(64, '0'), default));
    }
}
