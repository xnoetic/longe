using Longe.LocalStorage;

namespace Longe.Sandbox.Local;

/// <summary>
/// 本地世界 <c>workspace-write</c> 的可写根派生（dsh <c>dsh-sandbox/roots</c> 的 <c>writableRoots</c> 与
/// <c>workspaceWritableRoots</c>）：模式含义"workspace root、显式额外目录加平台临时区"的唯一归属。
/// Seatbelt profile 与 fs 写门都从这里取允许清单，所以不会出现"write 工具写不了 /tmp、bash 却能写"的
/// 不对称；两侧一致由 parity 测试钉住。
/// </summary>
public static class SandboxWritableRoots
{
    /// <summary>
    /// 一次受限执行可以写入的根：<see cref="SandboxPolicy.WorkspaceWrite"/> 允许 workspace root、宿主
    /// <c>/tmp</c> 与每用户平台临时目录（<see cref="Path.GetTempPath"/>——mkstemp 一族工具真正使用的
    /// 临时区，漏掉它等于拒绝该模式承诺的写入）；其余模式返回空清单——<see cref="SandboxPolicy.ReadOnly"/>
    /// 不授予任何根，<see cref="SandboxPolicy.DangerFullAccess"/> 不设围栏，也就不查询这份清单。
    /// </summary>
    /// <param name="policy">待派生允许清单的文件策略。</param>
    /// <param name="workspaceRoot">
    /// enforcing provider 已规范化的 workspace root（<see cref="SandboxState.CanonicalizeRoot"/>）；原样作为首项。
    /// </param>
    /// <returns>
    /// 规范化、按序去重的可写根：临时区与 Fs target key 共用 <see cref="SandboxState.CanonicalizeRoot"/>
    /// 身份（macOS 的 <c>/tmp</c> 就是 <c>/private/tmp</c>），因为 Seatbelt 过滤器和写门比较的都是解析后的路径。
    /// </returns>
    public static IReadOnlyList<string> For(SandboxPolicy policy, string workspaceRoot)
        => For(policy, workspaceRoot, [], Path.GetTempPath());

    /// <summary>
    /// 同 <see cref="For(SandboxPolicy, string)"/>，另外授予策略 authority 声明的显式额外目录
    /// （<see cref="ISandboxPolicyState.AdditionalWritableRoots"/>）。额外目录按 <see cref="WorkspaceRoots"/>
    /// 逐项校验，排在 workspace root 之后、临时区之前。
    /// </summary>
    /// <exception cref="SandboxException"><see cref="SandboxErrorCodes.InvalidRoot"/>：某个额外目录无法按原拼写兑现。</exception>
    public static IReadOnlyList<string> For(
        SandboxPolicy policy, string workspaceRoot, IReadOnlyList<string> additionalRoots)
        => For(policy, workspaceRoot, additionalRoots, Path.GetTempPath());

    /// <summary>同 <see cref="For(SandboxPolicy, string)"/>，每用户临时目录由调用方给出（测试缝：TMPDIR 是进程级状态）。</summary>
    internal static IReadOnlyList<string> For(SandboxPolicy policy, string workspaceRoot, string userTempPath)
        => For(policy, workspaceRoot, [], userTempPath);

    /// <summary>完整派生：workspace 所属根（<see cref="WorkspaceRoots"/>）之后接规范化的平台临时区。</summary>
    internal static IReadOnlyList<string> For(
        SandboxPolicy policy, string workspaceRoot, IReadOnlyList<string> additionalRoots, string userTempPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(userTempPath);
        var roots = new List<string>(WorkspaceRoots(policy, workspaceRoot, additionalRoots));
        if (roots.Count == 0)
        {
            return [];
        }

        foreach (var area in new[] { "/tmp", userTempPath })
        {
            // 不是完整限定路径的临时区不授予：Windows 上没有 "/tmp"，相对的 TMPDIR 若按进程 cwd
            // 解析就是在授予调用方从未点名的目录（上游 realpath 会这样做，这里有意更保守）。
            if (!Path.IsPathFullyQualified(area))
            {
                continue;
            }

            var root = CanonicalizeArea(area);
            if (!roots.Contains(root, StringComparer.Ordinal))
            {
                roots.Add(root);
            }
        }

        return roots;
    }

    /// <summary>
    /// 收窄域在场的有效写根（#1187）：<see cref="SessionSandboxScope"/> 是外层控制器施加的收窄上界，
    /// 只能收窄、不能拓宽会话自身的有效策略——本次有效策略给出会话侧允许面，与 scope 声明的写根求交。
    /// </summary>
    /// <param name="policy">本次执行的有效策略（含 per-call 覆盖）。</param>
    /// <param name="workspaceRoot">enforcing provider 已规范化的 workspace root。</param>
    /// <param name="scopeWriteRoots">控制器声明的 canonical 写根（收窄上界）。</param>
    /// <returns>
    /// 允许写入的根：<see cref="SandboxPolicy.ReadOnly"/> 下为空（收窄域救不回只读策略）；
    /// <see cref="SandboxPolicy.DangerFullAccess"/> 下会话自身不设围栏，上界即 scope 清单；
    /// <see cref="SandboxPolicy.WorkspaceWrite"/> 下取 workspace-write 缺省允许面（workspace + 平台临时区，
    /// 与 <see cref="SessionSandboxState"/> 的越界校验同一份）与 scope 写根的交集。
    /// </returns>
    public static IReadOnlyList<string> ScopedFor(
        SandboxPolicy policy, string workspaceRoot, IReadOnlyList<string> scopeWriteRoots)
    {
        ArgumentNullException.ThrowIfNull(scopeWriteRoots);
        return policy switch
        {
            // 只读策略没有任何可写根：scope 只收窄，不能把写权限放回来。
            SandboxPolicy.ReadOnly => [],
            // 完全权限的会话自身不设围栏，收窄域就是唯一上界。
            SandboxPolicy.DangerFullAccess => scopeWriteRoots,
            _ => Intersect(For(policy, workspaceRoot), scopeWriteRoots),
        };
    }

    /// <summary>
    /// 两份可写根清单的交集（按路径包含关系，规范化为「更窄的那一侧」）：两棵树不相交时该对不贡献任何根。
    /// 缺省授予面是根的并集，所以交集 = 逐对交集的并集；任一清单为空即交集为空。
    /// </summary>
    /// <param name="roots">会话自身允许的写根。</param>
    /// <param name="upperBound">收窄域声明的写根（上界）。</param>
    /// <returns>保序去重的交集根清单。</returns>
    internal static IReadOnlyList<string> Intersect(
        IReadOnlyList<string> roots, IReadOnlyList<string> upperBound)
    {
        var result = new List<string>(Math.Min(roots.Count, upperBound.Count));
        foreach (var root in roots)
        {
            foreach (var bound in upperBound)
            {
                var narrower = SandboxedFileSystem.IsUnder(bound, root)
                    ? root
                    : SandboxedFileSystem.IsUnder(root, bound) ? bound : null;
                if (narrower is null || result.Contains(narrower, StringComparer.Ordinal))
                {
                    continue;
                }

                result.Add(narrower);
            }
        }

        return result;
    }

    /// <summary>
    /// workspace 所属的可写根（dsh <c>workspaceWritableRoots</c>）：workspace root 加显式额外目录，保序去重；
    /// 与平台临时区分开。非 <see cref="SandboxPolicy.WorkspaceWrite"/> 一律为空——额外目录在
    /// <see cref="SandboxPolicy.ReadOnly"/> 下不授予任何东西，也不会被校验。
    /// </summary>
    /// <param name="policy">待派生允许清单的文件策略。</param>
    /// <param name="workspaceRoot">enforcing provider 已规范化的 workspace root；原样作为首项。</param>
    /// <param name="additionalRoots">策略 authority 声明的额外目录（执行世界拼写）。</param>
    /// <returns>workspace root 与已校验额外目录的物理路径，保序去重。</returns>
    /// <exception cref="SandboxException">
    /// <see cref="SandboxErrorCodes.InvalidRoot"/>：额外目录不是绝对路径、缺席、不是目录，或其物理路径与点名
    /// 拼写不同（符号链接等别名）——整次派生失败，不静默跳过该根。
    /// </exception>
    public static IReadOnlyList<string> WorkspaceRoots(
        SandboxPolicy policy, string workspaceRoot, IReadOnlyList<string> additionalRoots)
    {
        ArgumentException.ThrowIfNullOrEmpty(workspaceRoot);
        ArgumentNullException.ThrowIfNull(additionalRoots);
        if (policy != SandboxPolicy.WorkspaceWrite)
        {
            return [];
        }

        var roots = new List<string> { workspaceRoot };
        foreach (var requested in additionalRoots)
        {
            var root = AdditionalRoot(requested);
            if (!roots.Contains(root, StringComparer.Ordinal))
            {
                roots.Add(root);
            }
        }

        return roots;
    }

    /// <summary>
    /// 校验一个显式额外目录（dsh <c>additionalRoot</c>）：整条路径必须已存在（严格 realpath，不走缺席后缀
    /// 回退），是目录，且物理路径逐字等于点名路径的绝对拼写——可变的路径别名（符号链接）不能把授予
    /// 重定向到调用方没有点名的目录。
    /// </summary>
    internal static string AdditionalRoot(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\0') || !Path.IsPathFullyQualified(path))
        {
            throw Invalid(path, "expected an absolute directory path without NUL bytes");
        }

        string physical;
        try
        {
            physical = Path.TrimEndingDirectorySeparator(LocalRealPath.CanonicalizeExisting(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw Invalid(path, $"cannot read the directory: {error.Message}", error);
        }

        if (!Directory.Exists(physical))
        {
            throw Invalid(path, "expected an existing directory");
        }

        var spelled = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!string.Equals(physical, spelled, StringComparison.Ordinal))
        {
            throw Invalid(
                path,
                $"use the physical directory path \"{physical}\"; symlinked grants are not supported");
        }

        return physical;
    }

    private static SandboxException Invalid(string? path, string detail, Exception? inner = null)
        => new(SandboxErrorCodes.InvalidRoot, $"Invalid additional writable directory \"{path}\": {detail}", inner);

    private static string CanonicalizeArea(string path)
    {
        try
        {
            return SandboxState.CanonicalizeRoot(path);
        }
        catch (SandboxException)
        {
            // 缺席的临时区不走这里：CanonicalizeRoot 按 Fs target key 的缺席后缀规则给出"最近已存在
            // 祖先的 realpath + 缺席尾段"（上游 canonicalPath 对缺席路径直接返回原拼写，这里有意不同）。
            // 只有解析错误（ENOTDIR、EACCES、ELOOP 等）才回退到原拼写：非规范拼写不会匹配任何解析后的
            // 路径，而另造回退路径会授予调用方从未点名的目录。
            return Path.TrimEndingDirectorySeparator(path);
        }
    }
}
