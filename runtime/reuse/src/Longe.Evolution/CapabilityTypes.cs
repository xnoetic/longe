using System.Text.Json.Serialization;

namespace Longe.Evolution;

/// <summary>
/// 能力词表（设计 §4.1，v2）。裸词 + 四个带参前缀：<c>http:&lt;origin&gt;</c>、
/// <c>credential:&lt;name&gt;</c>、<c>config:&lt;row&gt;</c>、<c>replaces:&lt;row&gt;</c>。
/// 核对规则表版本随宿主发布（<see cref="Version"/>）。
/// <para>
/// #1100 起 http 能力从 host 收紧到 origin（scheme + host + port），token 形态为
/// <c>http:&lt;scheme&gt;://&lt;host&gt;:&lt;port&gt;</c>，且每个源只有一种合法拼写：
/// 解析后重新渲染必须与 token 逐字相等（<see cref="IsWellFormed"/> 不做静默规范化）。
/// 旧的 <c>http:&lt;host&gt;</c> 授权因此永远匹配不上运行时 token——预发布阶段不做迁移，
/// 需要按新写法重新授权（fail closed）。
/// </para>
/// </summary>
public static class CapabilityVocabulary
{
    /// <summary>能力规则表版本（v2，`#1100` 把 http 能力从 host 收紧到 origin）。</summary>
    public const int Version = 2;

    /// <summary>注册 agent 工具。</summary>
    public const string Tools = "tools";

    /// <summary>读会话状态与历史。</summary>
    public const string SessionRead = "session.read";

    /// <summary>读当前工作区文件。</summary>
    public const string FsRead = "fs.read";

    /// <summary>写当前工作区文件。</summary>
    public const string FsWrite = "fs.write";

    /// <summary>启动子进程。</summary>
    public const string Process = "process";

    /// <summary>
    /// 出站 HTTP 到指定源（<c>http:&lt;scheme&gt;://&lt;host&gt;:&lt;port&gt;</c>，如
    /// <c>http:https://api.example.com:443</c>）。静态扫描与清单声明用裸词
    /// <c>http</c>（主机名静态看不出来，§4.2）；运行时授权按精确源逐跳核对。
    /// </summary>
    public const string HttpPrefix = "http:";

    /// <summary>声明侧的裸 HTTP 能力词（等价于「经门面发出站 HTTP」）。</summary>
    public const string Http = "http";

    /// <summary>读指定名字的凭证（<c>credential:&lt;name&gt;</c>）。声明侧用裸词 <c>credentials</c>。</summary>
    public const string CredentialPrefix = "credential:";

    /// <summary>声明侧的裸凭证能力词（等价于「经门面读凭证」）。</summary>
    public const string Credentials = "credentials";

    /// <summary>插件运行时调用模型（按插件计 token）。</summary>
    public const string Llm = "llm";

    /// <summary>向会话追加事件或发消息。</summary>
    public const string SessionWrite = "session.write";

    /// <summary>监听并干预工具调用、提示词组装等切点。</summary>
    public const string Intercept = "intercept";

    /// <summary>下发浏览器前端模块。</summary>
    public const string Ui = "ui";

    /// <summary>改一方行的配置（<c>config:&lt;row&gt;</c>）。</summary>
    public const string ConfigPrefix = "config:";

    /// <summary>派生或重写接管一方行（<c>replaces:&lt;row&gt;</c>）。</summary>
    public const string ReplacesPrefix = "replaces:";

    /// <summary>写全局 skill。</summary>
    public const string InstructionsGlobal = "instructions:global";

    /// <summary>扫描器无法归因到中介服务的一切。</summary>
    public const string Unsafe = "unsafe";

    /// <summary>自动包络缺省：新产物无需首次授权即可使用的能力（设计 §4.4）。</summary>
    public static readonly IReadOnlyList<string> DefaultAutoEnvelope =
        [Tools, SessionRead, FsRead];

    private static readonly HashSet<string> Bare = new(StringComparer.Ordinal)
    {
        Tools, SessionRead, FsRead, FsWrite, Process, Llm, SessionWrite,
        Intercept, Ui, InstructionsGlobal, Unsafe, Http, Credentials,
    };

    private static readonly string[] Parameterized =
        [HttpPrefix, CredentialPrefix, ConfigPrefix, ReplacesPrefix];

    /// <summary>
    /// 声明核对（§4.2 detected ⊆ declared）：除精确相等外，裸词 <c>http</c>/
    /// <c>credentials</c> 由同前缀的任一参数化声明满足（声明 <c>http:foo</c>
    /// 即声明了经门面发出站 HTTP；反向不成立——参数化检测不满足裸声明的窄集？
    /// 不，裸声明 <c>http</c> 覆盖任意 <c>http:*</c> 检测，源在运行时才判定）。
    /// </summary>
    public static bool IsDeclared(IReadOnlyList<string> declared, string detected)
    {
        if (declared.Contains(detected, StringComparer.Ordinal))
        {
            return true;
        }

        var prefix = detected switch
        {
            Http => HttpPrefix,
            Credentials => CredentialPrefix,
            _ => null,
        };
        if (prefix is not null
            && declared.Any(d => d.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return true;
        }

        var detectedPrefix = ArgumentOf(detected) is { } arg ? detected[..(detected.Length - arg.Length)] : null;
        if (detectedPrefix is HttpPrefix or CredentialPrefix
            && (declared.Contains(Http, StringComparer.Ordinal)
                && detectedPrefix == HttpPrefix
                || declared.Contains(Credentials, StringComparer.Ordinal)
                && detectedPrefix == CredentialPrefix))
        {
            return true;
        }

        return false;
    }

    /// <summary>能力名是否合法：裸词命中词表，或带参前缀后跟非空非空白参数。</summary>
    /// <remarks>
    /// <c>http:</c> 前缀不走通用规则：参数必须是规范源 token（<see cref="TryParseHttpOrigin"/>），
    /// 否则视为非法——缺端口、大写主机、路径、userinfo、query、fragment、非 ASCII 主机等都拒绝。
    /// </remarks>
    public static bool IsWellFormed(string capability)
    {
        if (string.IsNullOrWhiteSpace(capability))
        {
            return false;
        }

        if (Bare.Contains(capability))
        {
            return true;
        }

        if (capability.StartsWith(HttpPrefix, StringComparison.Ordinal))
        {
            return TryParseHttpOrigin(capability, out _, out _, out _);
        }

        foreach (var prefix in Parameterized)
        {
            if (capability.StartsWith(prefix, StringComparison.Ordinal)
                && capability.Length > prefix.Length
                && !capability.AsSpan(prefix.Length).ContainsAny(" \t\n\r"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>带参能力的参数部分（<c>http:https://api.example.com:443</c> → <c>https://api.example.com:443</c>）。</summary>
    public static string? ArgumentOf(string capability)
    {
        foreach (var prefix in Parameterized)
        {
            if (capability.StartsWith(prefix, StringComparison.Ordinal))
            {
                return capability[prefix.Length..];
            }
        }

        return null;
    }

    /// <summary>
    /// 绝对 http/https URI 对应的规范 http 能力 token
    /// （<c>http:&lt;scheme&gt;://&lt;host&gt;:&lt;port&gt;</c>）；相对 URI、其他 scheme 或带
    /// scope/zone id 的 IPv6 源返回 <see langword="null"/>（调用方据此 fail closed）。
    /// <para>
    /// scheme 只接受 <c>http</c>/<c>https</c>（小写）；host 对 IPv6 用带方括号的压缩形
    /// （如 <c>[::1]</c>），其余用 <see cref="Uri.IdnHost"/>（小写 ASCII，IDN→punycode）；
    /// port 恒显式写出十进制 <see cref="Uri.Port"/>（含 80/443）。userinfo、path、query、
    /// fragment 不参与 token。
    /// </para>
    /// </summary>
    /// <param name="uri">待换算的目标 URI。</param>
    public static string? HttpCapabilityFor(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        // 带 zone id 的 IPv6（如 fe80::1%eth0）没有稳定的 socket 级来源语义，一律不支持。
        if (uri.IdnHost.Contains('%'))
        {
            return null;
        }

        var host = CanonicalHost(uri);
        return host is null ? null : $"{HttpPrefix}{uri.Scheme}://{host}:{uri.Port}";
    }

    /// <summary>
    /// 解析规范 http 源 token（<c>http:&lt;scheme&gt;://&lt;host&gt;:&lt;port&gt;</c>）。
    /// 只认规范拼写：token 必须是 <see cref="HttpCapabilityFor"/> 对同一 URI 的逐字输出，
    /// 缺端口、大写、非 ASCII 主机、前导零端口、尾随斜杠、路径、userinfo、query、fragment
    /// 等一律返回 <see langword="false"/>（不做规范化）。
    /// </summary>
    /// <param name="capability">待解析的能力 token。</param>
    /// <param name="scheme">解析出的规范 scheme（<c>http</c> 或 <c>https</c>）。</param>
    /// <param name="host">解析出的规范 host（IPv6 带方括号）。</param>
    /// <param name="port">解析出的端口。</param>
    public static bool TryParseHttpOrigin(
        string capability, out string scheme, out string host, out int port)
    {
        scheme = "";
        host = "";
        port = 0;
        if (string.IsNullOrEmpty(capability)
            || !capability.StartsWith(HttpPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var argument = capability[HttpPrefix.Length..];
        if (!Uri.TryCreate(argument, UriKind.Absolute, out var uri)
            || HttpCapabilityFor(uri) is not { } canonical
            || !string.Equals(capability, canonical, StringComparison.Ordinal))
        {
            return false;
        }

        scheme = uri.Scheme;
        host = CanonicalHost(uri)!;
        port = uri.Port;
        return true;
    }

    /// <summary>
    /// 为非规范的 <c>http:</c> 能力 token 推导规范写法，供错误信息与告警引用。
    /// <para>
    /// 参数里含 <c>://</c> 时按 URI 解析；不含时按 <c>https://</c> + 参数解析
    /// （例如 <c>http:example.com</c> → <c>http:https://example.com:443</c>）。
    /// 推不出（非 <c>http:</c> 前缀、参数为空、URI 无法解析或 scheme 不受支持）返回
    /// <see langword="null"/>。
    /// </para>
    /// </summary>
    /// <param name="capability">待修正的能力 token。</param>
    public static string? SuggestHttpCapability(string capability)
    {
        if (string.IsNullOrWhiteSpace(capability)
            || !capability.StartsWith(HttpPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var argument = capability[HttpPrefix.Length..].Trim();
        if (argument.Length == 0)
        {
            return null;
        }

        var candidate = argument.Contains("://", StringComparison.Ordinal)
            ? argument
            : $"{Uri.UriSchemeHttps}://{argument}";
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            ? HttpCapabilityFor(uri)
            : null;
    }

    /// <summary>规范 host 文本：IPv6 用带方括号的压缩形，其余用 <see cref="Uri.IdnHost"/>。</summary>
    private static string? CanonicalHost(Uri uri)
    {
        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        return host.Length == 0 ? null : host;
    }
}

/// <summary>
/// 一次能力扫描的单个发现点：<c>Site</c> 是 <c>Namespace.Type.Method</c> 文本形态
/// 的调用点；<c>Api</c> 是被引用的成员/类型。
/// </summary>
public sealed record CapabilityFinding(
    string Capability,
    string Api,
    string Site);

/// <summary>
/// 能力扫描报告（设计 §4.2）：<c>Detected</c> 为去重后的实际能力集合；
/// <c>UnsafeSites</c> 为无法归因（unsafe）的调用点清单，回给构建者/授权卡。
/// </summary>
public sealed record CapabilityScanReport(
    int Schema,
    string? PackageId,
    IReadOnlyList<string> Declared,
    IReadOnlyList<string> Detected,
    IReadOnlyList<CapabilityFinding> Findings,
    IReadOnlyList<CapabilityFinding> UnsafeSites,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> PrivateAssemblies)
{
    /// <summary>检测集是否 ⊆ 声明集（裸 http/credentials 由参数化声明满足）。</summary>
    public bool DetectedWithinDeclared
        => Detected.All(d => CapabilityVocabulary.IsDeclared(Declared, d));

    /// <summary>是否含 unsafe 发现。</summary>
    public bool HasUnsafe => UnsafeSites.Count > 0;

    /// <summary>超出声明的检测能力。</summary>
    public IReadOnlyList<string> UndeclaredDetected
        => Detected.Where(c => !CapabilityVocabulary.IsDeclared(Declared, c))
            .Distinct(StringComparer.Ordinal).ToArray();
}

/// <summary>一条能力授权（设计 §4.4）。</summary>
/// <param name="ArtifactId">插件包 <c>packageId</c>、配置行 id 或 skill 路径。</param>
/// <param name="Capability">能力词表项。</param>
/// <param name="GrantedBy">授予者（恒为 <c>user</c>）。</param>
/// <param name="GrantedAt">授予时间（UTC）。</param>
/// <param name="Note">可选备注（如授予时的代号）。</param>
public sealed record CapabilityGrant(
    string ArtifactId,
    string Capability,
    string GrantedBy,
    DateTimeOffset GrantedAt,
    string? Note);

/// <summary>
/// 授权表快照：<c>Effective</c> 已生效；<c>PendingExternal</c> 为外部写入
/// <c>grants.json</c> 新增、等待用户逐条确认的授权（不生效）。
/// </summary>
public sealed record CapabilityGrantsSnapshot(
    IReadOnlyList<CapabilityGrant> Effective,
    IReadOnlyList<CapabilityGrant> PendingExternal);

/// <summary>
/// 能力授权表（设计 §4.4）：<c>&lt;ledger&gt;/grants.json</c>，owner-only 原子发布，
/// 按 profile 分开。所有 agent 工具都不得授予；写入只许用户动作。
/// </summary>
public interface ICapabilityGrants
{
    /// <summary>读取一次快照（生效集 + 待确认的外部新增）。</summary>
    ValueTask<CapabilityGrantsSnapshot> SnapshotAsync(CancellationToken cancellation = default);

    /// <summary>(artifactId, capability) 当前是否生效。</summary>
    ValueTask<bool> IsGrantedAsync(
        string artifactId, string capability, CancellationToken cancellation = default);

    /// <summary>同步放行判定（门面热路径）：实现须保证零阻塞（缓存 + mtime 探测之类）。</summary>
    bool IsGranted(string artifactId, string capability);

    /// <summary>批量授予（仅用户动作）。幂等：已生效的授权原样保留。</summary>
    ValueTask GrantAsync(
        string artifactId,
        IReadOnlyList<string> capabilities,
        string? note = null,
        CancellationToken cancellation = default);

    /// <summary>撤销一项授权；不存在时幂等成功。</summary>
    ValueTask RevokeAsync(
        string artifactId, string capability, CancellationToken cancellation = default);

    /// <summary>确认一条外部新增的授权（用户逐条确认后才生效）。</summary>
    ValueTask ConfirmExternalAsync(
        string artifactId, string capability, CancellationToken cancellation = default);
}

/// <summary>
/// 能力门面（设计 §4.3）：自产插件经它拿到出站 HTTP、凭证、模型三类能力，
/// 运行时按授权放行；绕过门面直连底层服务由扫描器判 <c>unsafe</c>。
/// </summary>
public interface IPluginCapabilities
{
    /// <summary>
    /// 按调用方插件的 Cordis <see cref="Cordis.Context"/> 绑定产物身份
    /// （组合行/包）；返回的作用域持有该产物的授权视图。
    /// </summary>
    IPluginCapabilityScope For(Cordis.Context context);
}

/// <summary>
/// IL/client.js 能力扫描器缝（#462 §4.2）：实现放在能引用包准入层的程序集
/// （<c>Longe.PluginPackages</c>），演化控制器经此调用——规则表版本见
/// <see cref="CapabilityVocabulary.Version"/>。
/// </summary>
public interface ICapabilityScanner
{
    /// <summary>
    /// 扫描工程根（含 manifest + 构建输出 + client.js）产出能力报告。
    /// 失败（manifest 非法/读不到构建输出/admission 失败）抛
    /// <see cref="EvolutionException"/>（<see cref="EvolutionErrorCodes.CapabilityScanFailed"/>）。
    /// </summary>
    ValueTask<CapabilityScanReport> ScanAsync(
        string projectRoot,
        Func<string, bool>? builtinNameExists = null,
        CancellationToken cancellation = default);
}

/// <summary>绑定到单个产物的能力视图：每次取用都按授权表现况判定。</summary>
public interface IPluginCapabilityScope
{
    /// <summary>绑定产物的 artifact id（<c>package:&lt;packageId&gt;</c> 或 <c>builtin:&lt;type&gt;</c>）。</summary>
    string ArtifactId { get; }

    /// <summary>
    /// 出站 HTTP：只放行已授权的源 <c>http:&lt;scheme&gt;://&lt;host&gt;:&lt;port&gt;</c>；重定向的每一跳也核对。
    /// 未授权源的请求不会发出：门面记一条拒绝，宿主 egress 抛 <c>HttpEgressDeniedException</c>；
    /// 能力面本身不可用（未装 egress）时抛 <see cref="CapabilityDeniedException"/>。
    /// <para>
    /// 授权粒度是 <b>origin</b>（scheme + host + port，每个源只有一种合法拼写）：重定向跟随时，
    /// 同 host 换端口、https→http 降级与换 host 都要求目标源被单独授予。在此之上还有头拷贝规则：
    /// 跳到另一个源（scheme/host/port 任一变化）时，下一跳只保留无凭据语义的标准请求头，
    /// 其余（含插件自己设的凭据头）一律不复制。
    /// </para>
    /// <para>
    /// 携带凭据的出站应改用 <see cref="Http(Boolean)"/> 的不跟随形态：重定向链本身
    /// 不可信，无论头如何剥离，下一跳到底是谁由对端决定。
    /// </para>
    /// </summary>
    HttpClient Http();

    /// <summary>
    /// 出站 HTTP，并可选择是否跟随重定向（#1099）。
    /// <para>
    /// <paramref name="followRedirects"/> 为 <see langword="true"/> 时等价于
    /// <see cref="Http"/>；为 <see langword="false"/> 时只发一跳：首个请求仍先核对
    /// 源 <c>http:&lt;scheme&gt;://&lt;host&gt;:&lt;port&gt;</c> 授权，3xx 响应原样交回调用方，绝不发出第二跳。
    /// </para>
    /// <para>
    /// 默认实现只支持跟随形态，<paramref name="followRedirects"/> 为
    /// <see langword="false"/> 时抛 <see cref="NotSupportedException"/>（fail-closed）：
    /// 实现者不能静默退化成跟随，那会重新打开凭据外泄面。
    /// </para>
    /// </summary>
    /// <param name="followRedirects">是否跟随重定向。</param>
    HttpClient Http(bool followRedirects)
        => followRedirects
            ? Http()
            : throw new NotSupportedException(
                "this capability scope cannot disable redirect following");

    /// <summary>读名为 <paramref name="name"/> 的凭证；需要 <c>credential:&lt;name&gt;</c> 授权。</summary>
    ValueTask<string?> CredentialAsync(string name, CancellationToken cancellation = default);

    /// <summary>模型调用客户端（需要 <c>llm</c> 授权）；按插件计 token。</summary>
    Microsoft.Extensions.AI.IChatClient Llm();
}

/// <summary>能力门面拒绝：授权缺失或外部条件不允许。</summary>
public sealed class CapabilityDeniedException : Exception
{
    /// <summary>被拒绝的产物。</summary>
    public string ArtifactId { get; }

    /// <summary>被拒绝的能力。</summary>
    public string Capability { get; }

    /// <summary>Creates the exception.</summary>
    public CapabilityDeniedException(string artifactId, string capability, string message)
        : base(message)
    {
        ArtifactId = artifactId;
        Capability = capability;
    }
}

/// <summary>门面拒绝记录（喂给观察期指标，P4 消费）。</summary>
public sealed record CapabilityDenial(
    string ArtifactId,
    string Capability,
    string Detail,
    DateTimeOffset AtUtc);
