namespace Longe.Core;

/// <summary>
/// 客户端提交时区的 IANA 规范化。zone identity 会落在 durable record 上、
/// 由另一个进程再次解析：别名与 Windows id 在读侧不相等，因此任何入库值都必须
/// 先解析成规范 IANA id，而不是透传调用方原串。
/// </summary>
/// <remarks>
/// 本 helper 不拥有失败词汇表——每个调用边界抛自己的拒绝异常，
/// 这里只以 <c>false</c> 表示「不可规范化」。
/// </remarks>
public static class IanaTimeZone
{
    /// <summary>
    /// 单个输入的 Link 链最大跟随步数（tzdb 的 Link 可以指向另一个 Link）；
    /// 超过上限或遇到环一律按「不可规范化」处理，防止畸形表把解析拖成无限循环。
    /// </summary>
    internal const int MaxLinkChainLength = 16;

    /// <summary>
    /// 本机 <c>tzdata.zi</c> Link 表的进程级只读缓存。进程级 static 在这里是正确的：
    /// 表内容来自宿主 OS 的 zoneinfo，不是插件间共享的权威状态，进程内视为不变；
    /// 本程序集由 Default ALC 共享给所有插件 ALC，因此全进程只有这一份。
    /// 运行期间宿主升级 tzdata 不会刷新缓存，与 <see cref="TimeZoneInfo"/> 自身的缓存语义一致。
    /// </summary>
    private static readonly Lazy<IReadOnlyDictionary<string, string>?> DefaultLinkTable =
        new(LoadLinkTable);

    /// <summary>
    /// 生产解析源：本机 <see cref="TimeZoneInfo"/> 查询、Windows→IANA 转换与 <see cref="DefaultLinkTable"/>。
    /// 无可变状态，进程级 static 安全。
    /// </summary>
    private static readonly IanaTimeZoneProbe SystemProbe = new(
        id => ResolveOrNull(id)?.Id,
        value => TimeZoneInfo.TryConvertWindowsIdToIanaId(value, out var iana) && !string.IsNullOrEmpty(iana)
            ? iana
            : null,
        () => DefaultLinkTable.Value);

    /// <summary>
    /// 尝试把调用方提供的时区值解析成规范 IANA id。拒绝：空串、前后空白、
    /// 无法解析或无法转换的裸标识（<c>Asia</c>）与目录形输入（<c>Asia/</c>）；
    /// <c>UTC</c> 显式接受并原样返回。Windows id（如 <c>China Standard Time</c>）
    /// 显式归一为其 IANA 等价物。已知边界：IANA 别名（<c>US/Pacific</c>、
    /// <c>Asia/Calcutta</c>、<c>Europe/Kiev</c> 等 tzdb backward Link 名）在本机
    /// zoneinfo 能直接解析时按解析结果原样返回（macOS 即如此），在缺失这些链接
    /// 文件的 Unix（Debian 13 / Ubuntu 23.04 起把 backward 拆进 tzdata-legacy，
    /// 默认不装）上改为读取 zoneinfo 根目录的 <c>tzdata.zi</c>（<c>TZDIR</c> 优先）
    /// 的 <c>L 目标 别名</c> 行，把别名折叠到目标 primary 名；读不到 Link 表时
    /// 别名仍按不可规范化处理。durable 跨平台一致性只对 Windows-id 输入与
    /// primary 名输入承诺，别名类输入在不同平台可能一个保留原拼写、另一个折叠到目标名。
    /// </summary>
    /// <param name="value">调用方原始输入。</param>
    /// <param name="canonical">解析结果的规范 IANA id；失败时为空串。</param>
    /// <returns>可规范化时返回 <c>true</c>。</returns>
    public static bool TryCanonicalizeIanaTimeZone(string? value, out string canonical)
        => TryCanonicalizeIanaTimeZone(value, out canonical, SystemProbe);

    /// <summary>
    /// 尝试把当前进程宿主本地时区规范化为 IANA id。先按 <see cref="TryCanonicalizeIanaTimeZone(string?, out string)"/>
    /// 直接解析；当宿主返回无斜杠的遗留 tzdb 别名（如 macOS 上的 <c>PRC</c>、<c>ROK</c>）时，
    /// 仅对系统提供的 <see cref="TimeZoneInfo"/> 再经 IANA→Windows→IANA 折叠，不放宽外部输入校验。
    /// </summary>
    /// <param name="canonical">解析结果的规范 IANA id；失败时为空串。</param>
    /// <returns>可规范化时返回 <c>true</c>。</returns>
    public static bool TryCanonicalizeLocalTimeZone(out string canonical)
        => TryCanonicalizeLocalTimeZone(TimeZoneInfo.Local, out canonical);

    /// <summary>
    /// 尝试把指定的宿主本地 <see cref="TimeZoneInfo"/> 规范化为 IANA id。
    /// </summary>
    /// <param name="local">宿主本地时区实例。</param>
    /// <param name="canonical">解析结果的规范 IANA id；失败时为空串。</param>
    /// <returns>可规范化时返回 <c>true</c>。</returns>
    public static bool TryCanonicalizeLocalTimeZone(TimeZoneInfo local, out string canonical)
    {
        ArgumentNullException.ThrowIfNull(local);
        return TryCanonicalizeLocalTimeZone(
            local.Id,
            out canonical,
            SystemProbe,
            id => TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && !string.IsNullOrEmpty(win)
                ? win
                : null);
    }

    /// <summary>可注入解析源的本地时区规范化；生产路径走 <see cref="TryCanonicalizeLocalTimeZone(TimeZoneInfo, out string)"/>。</summary>
    internal static bool TryCanonicalizeLocalTimeZone(
        string? localId,
        out string canonical,
        IanaTimeZoneProbe probe,
        Func<string, string?> ianaToWindows)
    {
        if (TryCanonicalizeIanaTimeZone(localId, out canonical, probe))
        {
            return true;
        }

        if (string.IsNullOrEmpty(localId)
            || localId.Trim().Length != localId.Length
            || localId.Contains('/', StringComparison.Ordinal))
        {
            canonical = string.Empty;
            return false;
        }

        var windowsId = ianaToWindows(localId);
        return !string.IsNullOrEmpty(windowsId)
            && TryCanonicalizeIanaTimeZone(windowsId, out canonical, probe);
    }

    /// <summary>可注入解析源的核心实现；生产路径走 <see cref="SystemProbe"/>。</summary>
    internal static bool TryCanonicalizeIanaTimeZone(
        string? value,
        out string canonical,
        IanaTimeZoneProbe probe)
    {
        canonical = string.Empty;
        if (string.IsNullOrEmpty(value) || value.Trim().Length != value.Length)
        {
            return false;
        }

        // 裸区域名（Asia）与任意裸标识一律拒绝：durable id 必须是 Area/Location 或 UTC。
        if (value == "UTC")
        {
            canonical = "UTC";
            return true;
        }

        if (value.Contains('/', StringComparison.Ordinal))
        {
            return TryCanonicalizeAreaLocation(value, out canonical, probe);
        }

        // 不含 '/' 的输入只可能是 Windows id（如 China Standard Time）：
        // 显式归一为其 IANA 等价物；转换不了的裸标识（Asia）一律拒绝。
        var fromWindows = probe.WindowsToIana(value);
        return !string.IsNullOrEmpty(fromWindows)
            && TryCanonicalizeAreaLocation(fromWindows, out canonical, probe);
    }

    private static bool TryCanonicalizeAreaLocation(
        string value,
        out string canonical,
        IanaTimeZoneProbe probe)
    {
        canonical = string.Empty;
        var candidate = CanonicalCandidateOrNull(value, probe);

        // 稳定性复核：候选 id 自身必须可解析，保证 canonicalize(canonicalize(x)) 稳定。
        if (candidate is null || probe.ResolveId(candidate) is null)
        {
            return false;
        }

        canonical = candidate;
        return true;
    }

    private static string? CanonicalCandidateOrNull(string value, IanaTimeZoneProbe probe)
    {
        var resolvedId = probe.ResolveId(value);
        if (resolvedId is null)
        {
            // 直接解析失败后再试「当成 Windows id 转换」，两条都失败才查 Link 表。
            var viaWindows = probe.WindowsToIana(value);
            resolvedId = viaWindows is null ? null : probe.ResolveId(viaWindows);
            if (resolvedId is null)
            {
                return ResolveViaLinksOrNull(value, probe);
            }
        }

        // 解析成功但实例持有 Windows id（Windows 数据库或 ICU Unix 的 Windows 查询）时，
        // 经 Windows→IANA 转换产出规范名；持有 IANA id 时按解析结果返回而非入参别名。
        if (!resolvedId.Contains('/', StringComparison.Ordinal))
        {
            var iana = probe.WindowsToIana(resolvedId);
            return string.IsNullOrEmpty(iana) ? null : iana;
        }

        return resolvedId;
    }

    /// <summary>
    /// 沿 tzdb Link 表把别名折叠到可解析的目标名：逐跳跟随（目标本身也可能是 Link），
    /// 记录已访问别名以拒绝环，超过 <see cref="MaxLinkChainLength"/> 同样拒绝。
    /// 表缺失、别名不在表内或链尾目标不可解析时返回 <c>null</c>。
    /// </summary>
    private static string? ResolveViaLinksOrNull(string value, IanaTimeZoneProbe probe)
    {
        var links = probe.Links();
        if (links is null || links.Count == 0)
        {
            return null;
        }

        var current = value;
        var visited = new HashSet<string>(StringComparer.Ordinal) { value };
        for (var depth = 0; depth < MaxLinkChainLength; depth++)
        {
            if (!links.TryGetValue(current, out var target) || string.IsNullOrEmpty(target))
            {
                return null;
            }

            if (!visited.Add(target))
            {
                return null;
            }

            if (probe.ResolveId(target) is not null)
            {
                return target;
            }

            current = target;
        }

        return null;
    }

    private static TimeZoneInfo? ResolveOrNull(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception)
        {
            // 查找失败没有需要区分的语义：目录形输入（"Asia/"）在 Unix 上抛
            // SecurityException，ICU 差异还可能抛 IOException 等——一律不可规范化。
            return null;
        }
    }

    /// <summary>读取本机 tzdata 的 Link 表：`TZDIR`（缺省 `/usr/share/zoneinfo`）下的 `tzdata.zi`。</summary>
    /// <returns>别名 → 目标的只读表；Windows、文件缺失或不可读时为 <c>null</c>。</returns>
    private static IReadOnlyDictionary<string, string>? LoadLinkTable()
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        string path;
        try
        {
            var root = Environment.GetEnvironmentVariable("TZDIR");
            if (string.IsNullOrWhiteSpace(root))
            {
                root = "/usr/share/zoneinfo";
            }

            path = Path.Combine(root, "tzdata.zi");
        }
        catch (ArgumentException)
        {
            // TZDIR 含非法路径字符：等价于「读不到 Link 表」。
            return null;
        }

        return LoadLinkTableFrom(path);
    }

    /// <summary>解析指定 `tzdata.zi` 的 Link 行；文件缺失、不可读或无 Link 行时返回 <c>null</c>。</summary>
    /// <param name="path">`tzdata.zi` 路径。</param>
    /// <returns>别名 → 目标的只读表。</returns>
    internal static IReadOnlyDictionary<string, string>? LoadLinkTableFrom(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var links = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(path))
            {
                if (!TryParseLinkLine(line, out var target, out var alias))
                {
                    continue;
                }

                links[alias] = target;
            }

            return links.Count == 0 ? null : links;
        }
        catch (Exception)
        {
            // IO/权限/解码失败与格式异常同义：没有可用的 Link 表。
            return null;
        }
    }

    /// <summary>识别 tzdata.zi 的 Link 行（`L 目标 别名`，兼容 `Link` 关键字）；其余行一律忽略。</summary>
    private static bool TryParseLinkLine(string line, out string target, out string alias)
    {
        target = string.Empty;
        alias = string.Empty;
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || (parts[0] != "L" && parts[0] != "Link"))
        {
            return false;
        }

        target = parts[1];
        alias = parts[2];
        return true;
    }
}

/// <summary>
/// 可注入的时区解析源：解析 id → 实际 id、Windows id → IANA、以及本机 Link 表。
/// 生产实现见 <see cref="IanaTimeZone"/> 的私有探针；测试用它把「本机有哪些 zone、
/// Link 表长什么样」变成显式输入，避免依赖宿主是否装了 tzdata-legacy。
/// </summary>
internal readonly record struct IanaTimeZoneProbe(
    Func<string, string?> ResolveId,
    Func<string, string?> WindowsToIana,
    Func<IReadOnlyDictionary<string, string>?> Links);
