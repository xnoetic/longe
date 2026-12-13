namespace Longe.LocalStorage;

/// <summary>
/// 本地路径的 realpath 身份（dsh fs-local <c>realpath.native</c> 的等价物）：POSIX 调用 libc
/// <c>realpath(3)</c>，Windows 取 <c>GetFinalPathNameByHandleW</c> 的最终路径。祖先链接、链接链、
/// 大小写与短名别名都交给 OS 解析，同一文件经不同拼写得到同一身份；POSIX 的 <c>..</c> 按物理
/// 语义跨过链接（与内核、shell 一致），Windows 在查找前按原生规则词法折叠。
/// </summary>
public static class LocalRealPath
{
    /// <summary>
    /// 计算一个绝对路径（目标可以尚不存在）的 realpath 身份（dsh <c>resolveLocalTarget</c>）：存在时
    /// 就是它的 realpath；缺席时 realpath 最近的已存在祖先，再原样接回缺席后缀（文件名与尚未创建的
    /// 中间目录），所以经链接祖先到达的目标在创建前后身份不变。连文件系统根都无法解析时保留原拼写。
    /// </summary>
    /// <param name="path">绝对路径；POSIX 保留其中 <c>..</c> 的物理语义，Windows 先按原生规则词法归一化。</param>
    /// <returns>realpath 身份。</returns>
    /// <exception cref="ArgumentException">路径为空、含 NUL 字符或不是绝对路径。</exception>
    /// <exception cref="DirectoryNotFoundException">
    /// 某个父段不是目录，或 POSIX 的 <c>..</c> 越过了缺席目录——目标既不存在也无法被创建。
    /// </exception>
    /// <exception cref="UnauthorizedAccessException">解析途中缺少目录搜索权限。</exception>
    /// <exception cref="IOException">链接环、路径过长或其它 I/O 故障；不伪装成缺席。</exception>
    public static string Canonicalize(string path)
    {
        var absolute = Absolute(path);

        if (TryResolve(absolute, out var resolved))
        {
            return resolved;
        }

        var missing = new List<string>();
        var current = Path.TrimEndingDirectorySeparator(absolute);
        while (Path.GetDirectoryName(current) is { } parent)
        {
            var name = Path.GetFileName(current);
            if (name is not ("" or "."))
            {
                missing.Insert(0, name);
            }

            current = parent;
            if (!TryResolve(current, out var ancestor))
            {
                continue;
            }

            // POSIX 的 `..` 是物理父目录：越过缺席目录就无从定位（Windows 已在查找前词法折叠）。
            if (missing.Contains(".."))
            {
                throw new DirectoryNotFoundException(
                    $"cannot resolve \"{path}\": parent traversal crosses a missing directory");
            }

            // Windows 对 `file\child` 报缺席而不是 ENOTDIR：已存在的祖先必须是目录，否则目标无法创建。
            if (OperatingSystem.IsWindows() && !Directory.Exists(ancestor))
            {
                throw new DirectoryNotFoundException(
                    $"cannot resolve \"{path}\": a parent path segment is not a directory");
            }

            return Path.Join([ancestor, .. missing]);
        }

        return absolute;
    }

    /// <summary>
    /// 严格形态（dsh <c>fs.realpath</c>，即 libuv <c>realpath.native</c>）：整条路径必须已存在，直接返回
    /// 它的 realpath，不做 <see cref="Canonicalize"/> 的缺席后缀回退。要求目标已存在的调用方（工作区目录、
    /// 两端都须可解析的目录比较）用它，而不是先 <see cref="Canonicalize"/> 再补存在性检查——目标若在两步
    /// 之间出现，缺席后缀的原拼写会被当成身份。
    /// </summary>
    /// <param name="path">绝对路径；<c>..</c> 的语义与 <see cref="Canonicalize"/> 相同。</param>
    /// <returns>realpath 身份。</returns>
    /// <exception cref="ArgumentException">路径为空、含 NUL 字符或不是绝对路径。</exception>
    /// <exception cref="FileNotFoundException">目标或某个祖先缺席；Windows 把穿过普通文件的路径也报为缺席。</exception>
    /// <exception cref="DirectoryNotFoundException">POSIX 上某个父段不是目录。</exception>
    /// <exception cref="UnauthorizedAccessException">解析途中缺少目录搜索权限。</exception>
    /// <exception cref="IOException">链接环、路径过长或其它 I/O 故障；不伪装成缺席。</exception>
    public static string CanonicalizeExisting(string path)
        => TryResolve(Absolute(path), out var resolved)
            ? resolved
            : throw new FileNotFoundException($"cannot resolve \"{path}\": no such file or directory", path);

    private static string Absolute(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path.Contains('\0'))
        {
            throw new ArgumentException("local path contains a null character", nameof(path));
        }

        if (!Path.IsPathRooted(path))
        {
            throw new ArgumentException($"local path is not absolute: {path}", nameof(path));
        }

        return OperatingSystem.IsWindows() ? Path.GetFullPath(path) : path;
    }

    private static bool TryResolve(string path, out string resolved)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.TryResolveRealPath(path, out resolved)
            : UnixPathSecurity.TryResolveRealPath(path, out resolved);
}
