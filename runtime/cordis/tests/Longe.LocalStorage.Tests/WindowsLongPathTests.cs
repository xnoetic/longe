using System.Text;

namespace Longe.LocalStorage.Tests;

/// <summary>
/// Windows 长路径（&gt;= MAX_PATH）回归：<see cref="WindowsPathSecurity"/> 的路径型 Win32 入口
/// （CreateFileW / MoveFileExW）必须先把已规范化的绝对路径转成 extended-length 形式，
/// 否则这些 API 在本机未开 <c>LongPathsEnabled</c> 时直接 ERROR_PATH_NOT_FOUND。
///
/// 背景（真实失败）：Windows 验收里 session staging 路径 296 字符，
/// <c>Inspect</c>/<c>AtomicFile</c> 的裸 CreateFileW 报「找不到指定路径」，
/// 而 testhost 清单已是 longPathAware（缺的是 registry 开关）。产品不应依赖机器开关，
/// 所以路径边界统一加 <c>\\?\</c>；.NET 的 FileStream/DirectoryInfo 自身已经处理长路径，
/// 只有本文件的路径型 P/Invoke 需要。
/// </summary>
public sealed class WindowsLongPathTests : IDisposable
{
    /// <summary>与 <c>WindowsPathSecurity.MaxPath</c> 对齐的 legacy 上限。</summary>
    private const int MaxPath = 260;

    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-long-path-");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string LongDrivePath()
        => "C:\\" + string.Join('\\', Enumerable.Repeat(new string('d', 24), 12));

    [Fact]
    public void Short_and_normalization_sensitive_paths_stay_verbatim()
    {
        // 短路径（< MAX_PATH）一律不动：常见路径继续走 Win32 既有归一化。
        Assert.Equal(@"C:\a\b", WindowsPathSecurity.ExtendedPath(@"C:\a\b"));
        Assert.Equal(@"\\server\share\a", WindowsPathSecurity.ExtendedPath(@"\\server\share\a"));
        Assert.Equal(@"relative\a", WindowsPathSecurity.ExtendedPath(@"relative\a"));
        Assert.Equal("", WindowsPathSecurity.ExtendedPath(""));
    }

    [Fact]
    public void Long_device_relative_and_non_canonical_paths_are_left_alone()
    {
        // 已 extended / 设备命名空间：不重复加、不篡改。
        Assert.Equal(@"\\?\C:\x", WindowsPathSecurity.ExtendedPath(@"\\?\C:\x"));
        Assert.Equal(@"\\.\pipe\longe", WindowsPathSecurity.ExtendedPath(@"\\.\pipe\longe"));

        // 非规范（`.`/`..`/混用分隔符/段尾空格或点）不加前缀：`\\?\` 会禁用这些归一化。
        var longDot = "C:\\" + string.Join('\\', Enumerable.Repeat(new string('d', 24), 11)) + "\\.\\x";
        Assert.Equal(longDot, WindowsPathSecurity.ExtendedPath(longDot));
        var longDotDot = "C:\\" + string.Join('\\', Enumerable.Repeat(new string('d', 24), 11)) + "\\..\\x";
        Assert.Equal(longDotDot, WindowsPathSecurity.ExtendedPath(longDotDot));
        var longTrailingDot = "C:\\" + string.Join('\\', Enumerable.Repeat(new string('d', 24), 12)) + ".";
        Assert.Equal(longTrailingDot, WindowsPathSecurity.ExtendedPath(longTrailingDot));
        var longForwardSlash = "C:/" + string.Join('/', Enumerable.Repeat(new string('d', 24), 12));
        Assert.Equal(longForwardSlash, WindowsPathSecurity.ExtendedPath(longForwardSlash));
        var longRelative = string.Join('\\', Enumerable.Repeat(new string('d', 24), 12));
        Assert.Equal(longRelative, WindowsPathSecurity.ExtendedPath(longRelative));
    }

    [Fact]
    public void Long_drive_and_unc_paths_get_the_extended_prefix()
    {
        var drive = LongDrivePath();
        Assert.True(drive.Length >= MaxPath);
        Assert.Equal(@"\\?\" + drive, WindowsPathSecurity.ExtendedPath(drive));

        var unc = "\\\\server\\share\\" + string.Join('\\', Enumerable.Repeat(new string('d', 24), 12));
        Assert.True(unc.Length >= MaxPath);
        Assert.Equal(@"\\?\UNC\" + unc[2..], WindowsPathSecurity.ExtendedPath(unc));
    }

    [Fact]
    public async Task Long_path_create_read_inspect_replace_and_cleanup_round_trips()
    {
        if (!OperatingSystem.IsWindows())
        {
            // extended-length 前缀是 Windows 语义；macOS/Linux 由 .NET 自身处理长路径。
            return;
        }

        var deep = _root;
        while (deep.Length < MaxPath)
        {
            deep = Path.Combine(deep, new string('d', 24));
        }

        var target = Path.Combine(deep, "session.jsonl.zstd");
        Assert.True(target.Length >= MaxPath, $"expected a long path, got {target.Length} chars");

        // 创建（目录走 .NET，已自带长路径处理；文件走 AtomicFile 的路径型 P/Invoke）
        OwnerOnlyPath.EnsureDirectory(deep);
        await AtomicFile.WriteAsync(
            target,
            Write("v1"),
            AtomicFilePermissions.OwnerOnly,
            AtomicFileTargetExpectation.Missing);

        // inspect / exact open（OwnerOnlyPath 内部全是路径型 CreateFileW）
        var identity = OwnerOnlyPath.CaptureFile(target);
        var open = OwnerOnlyPath.OpenFileIfExists(target);
        Assert.NotNull(open);
        using (open)
        {
            using var reader = new StreamReader(open!.Stream, Encoding.UTF8);
            Assert.Equal("v1", await reader.ReadToEndAsync());
        }

        // 原子替换（staging → MoveFileEx / File.Replace 都发生在更长的路径上）
        await AtomicFile.WriteAsync(
            target,
            Write("v2"),
            AtomicFilePermissions.OwnerOnly,
            AtomicFileTargetExpectation.Existing(identity));
        using (var replaced = OwnerOnlyPath.OpenFileIfExists(target)!)
        {
            using var reader = new StreamReader(replaced.Stream, Encoding.UTF8);
            Assert.Equal("v2", await reader.ReadToEndAsync());
        }

        // cleanup：删除整棵长路径子树后必须真的不存在
        Directory.Delete(_root, recursive: true);
        Assert.False(Directory.Exists(_root));
    }

    private static Func<FileStream, CancellationToken, ValueTask> Write(string text)
        => async (stream, cancellation) =>
            await stream.WriteAsync(Encoding.UTF8.GetBytes(text), cancellation).ConfigureAwait(false);
}
