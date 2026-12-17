using System.Net;
using System.Collections;
using System.Net.Sockets;

namespace Longe.Http;

/// <summary>Stable names for every Host-owned outbound HTTP channel.</summary>
public enum HttpEgressChannel
{
    /// <summary>Direct or multi-provider language-model traffic.</summary>
    Llm,

    /// <summary>Bounded web fetch traffic.</summary>
    WebFetch,

    /// <summary>Web search provider traffic.</summary>
    WebSearch,

    /// <summary>MCP Streamable HTTP traffic.</summary>
    McpHttp,

    /// <summary>MCP OAuth traffic（RFC 9728/8414 discovery、DCR、token 交换）；与 MCP 流量分开计量/审计。</summary>
    McpOAuth,
    /// <summary>OTLP telemetry export traffic.</summary>
    Telemetry,

    /// <summary>多账号模型服务用量与余额查询，不共享 endpoint cookies。</summary>
    Usage,

    /// <summary>开发者组件清单、SDK 归档与插件源码下载。</summary>
    DevKit,

    /// <summary>插件市场源码下载与参考源码拉取。</summary>
    PluginMarket,

    /// <summary>自产插件运行时经能力门面的出站（v0.24 #462），不共享 cookies。</summary>
    Plugin,

    /// <summary>显式配置的 EVM JSON-RPC；不共享 cookies。</summary>
    Evm,
}

/// <summary>能力门面门控拒绝：请求/重定向目标未被授权放行。</summary>
public sealed class HttpEgressDeniedException : Exception
{
    /// <summary>被拒绝的目标。</summary>
    public Uri? Destination { get; }

    /// <summary>Creates the exception.</summary>
    public HttpEgressDeniedException(Uri? destination, string message)
        : base(message)
    {
        Destination = destination;
    }
}

/// <summary>Whether one destination is reached directly or through the captured proxy authority.</summary>
public enum HttpEgressRouteKind
{
    /// <summary>The request connects without an HTTP proxy.</summary>
    Direct,

    /// <summary>The request delegates to the captured <see cref="IWebProxy"/>.</summary>
    Proxy,
}

/// <summary>Secret-free reason for one routing decision.</summary>
public enum HttpEgressRouteReason
{
    /// <summary>The captured proxy authority has no proxy for the destination.</summary>
    DelegateDirect,

    /// <summary>The captured proxy authority selected a proxy.</summary>
    DelegateProxy,

    /// <summary>The destination is loopback.</summary>
    Loopback,

    /// <summary>The destination addresses the current Host listener.</summary>
    SelfRoute,

    /// <summary>The destination matched an explicitly registered direct route.</summary>
    ExplicitDirect,
}

/// <summary>A secret-free routing decision for one outbound destination.</summary>
/// <param name="Kind">Whether the route is direct or proxied.</param>
/// <param name="Reason">Why the route was selected.</param>
public readonly record struct HttpEgressRoute(
    HttpEgressRouteKind Kind,
    HttpEgressRouteReason Reason);

/// <summary>A host and optional port that must connect directly.</summary>
public sealed class HttpEgressDirectRoute
{
    /// <summary>Creates one direct-route registration.</summary>
    /// <param name="host">DNS name or IP literal matched case-insensitively.</param>
    /// <param name="port">Optional exact port; omission matches every port.</param>
    /// <param name="channel">Optional exact channel; omission matches every channel.</param>
    public HttpEgressDirectRoute(
        string host,
        int? port = null,
        HttpEgressChannel? channel = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        Host = NormalizeHost(host);
        Port = port;
        Channel = channel;
    }

    /// <summary>Gets the normalized route host.</summary>
    public string Host { get; }

    /// <summary>Gets the exact route port, or null for every port.</summary>
    public int? Port { get; }

    /// <summary>Gets the exact channel, or null for every channel.</summary>
    public HttpEgressChannel? Channel { get; }

    internal bool Matches(HttpEgressChannel channel, Uri destination)
        => (Channel is null || Channel == channel)
            && (Port is null || Port == destination.Port)
            && string.Equals(Host, NormalizeHost(destination.Host), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeHost(string host)
        => host.Trim().TrimStart('[').TrimEnd(']').TrimEnd('.').ToLowerInvariant();
}

/// <summary>Trust tier assigned to one harness-spawned child.</summary>
public enum HttpChildTrustTier
{
    /// <summary>Host-controlled child allowed to inherit explicit proxy configuration.</summary>
    TrustedHost,

    /// <summary>User-operated interactive shell governed by public shell policy.</summary>
    InteractiveShell,

    /// <summary>Worker that evaluates model-authored code or workflows.</summary>
    ModelAuthoredWorker,

    /// <summary>Replay or test child that requires a deterministic proxy-free environment.</summary>
    ReplayOrTest,
}

/// <summary>Whether interactive shells inherit or remove explicit proxy variables.</summary>
public enum InteractiveShellProxyDisposition
{
    /// <summary>Inherit launch-time proxy variables.</summary>
    Inherit,

    /// <summary>Remove every proxy variable.</summary>
    Clean,
}

/// <summary>Secret-free routing or child-environment diagnostic.</summary>
/// <param name="VariableName">Proxy environment variable name, when applicable.</param>
/// <param name="Channel">Outbound channel, when applicable.</param>
/// <param name="RouteKind">Direct or proxy route kind, when applicable.</param>
/// <param name="Reason">Stable reason without URL, value, userinfo, or secret.</param>
public sealed record HttpEgressDiagnostic(
    string? VariableName,
    HttpEgressChannel? Channel,
    HttpEgressRouteKind? RouteKind,
    string Reason);

/// <summary>Known proxy environment variable names and case rules.</summary>
public static class HttpProxyEnvironment
{
    /// <summary>All .NET proxy environment variable spellings.</summary>
    public static IReadOnlyList<string> Names { get; } = Array.AsReadOnly(
    [
        "http_proxy",
        "HTTP_PROXY",
        "https_proxy",
        "HTTPS_PROXY",
        "all_proxy",
        "ALL_PROXY",
        "no_proxy",
        "NO_PROXY",
    ]);

    /// <summary>Returns whether a name carries proxy routing configuration.</summary>
    public static bool IsProxyVariable(string name)
        => Names.Contains(name, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Immutable launch-time proxy environment policy for child processes.</summary>
public sealed class HttpChildEnvironmentPolicy
{
    private readonly IReadOnlyDictionary<string, string> _captured;
    private readonly InteractiveShellProxyDisposition _interactiveShellProxy;
    private readonly bool _caseInsensitive;
    private readonly IReadOnlyList<HttpEgressDiagnostic> _diagnostics;

    internal HttpChildEnvironmentPolicy(
        IReadOnlyDictionary<string, string> captured,
        InteractiveShellProxyDisposition interactiveShellProxy,
        bool caseInsensitive,
        IReadOnlyList<HttpEgressDiagnostic> diagnostics)
    {
        _captured = captured;
        _interactiveShellProxy = interactiveShellProxy;
        _caseInsensitive = caseInsensitive;
        _diagnostics = diagnostics;
    }

    /// <summary>Gets the secret-free diagnostics emitted by the last overlay creation.</summary>
    public IReadOnlyList<HttpEgressDiagnostic> Diagnostics => _diagnostics;

    /// <summary>
    /// Creates the proxy-variable overlay for a trust tier. Null values are
    /// tombstones and no returned value is included in diagnostics.
    /// </summary>
    public IReadOnlyDictionary<string, string?> CreateOverlay(HttpChildTrustTier trustTier)
    {
        var comparer = _caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var overlay = new Dictionary<string, string?>(comparer);
        foreach (var name in HttpProxyEnvironment.Names)
        {
            overlay[name] = null;
        }

        if (trustTier == HttpChildTrustTier.ReplayOrTest
            || trustTier == HttpChildTrustTier.InteractiveShell
                && _interactiveShellProxy == InteractiveShellProxyDisposition.Clean)
        {
            return overlay;
        }

        foreach (var (name, value) in _captured)
        {
            overlay[name] = (trustTier is HttpChildTrustTier.ModelAuthoredWorker
                    or HttpChildTrustTier.InteractiveShell)
                    && HasUserInfoCredential(value)
                ? null
                : value;
        }

        return overlay;
    }

    /// <summary>Builds a fresh child environment without mutating the supplied parent snapshot.</summary>
    public Dictionary<string, string> CreateEnvironment(
        IReadOnlyDictionary<string, string> parent,
        HttpChildTrustTier trustTier,
        bool? environmentNamesCaseInsensitive = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        var comparer = environmentNamesCaseInsensitive ?? _caseInsensitive
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var result = new Dictionary<string, string>(parent, comparer);
        foreach (var (name, value) in CreateOverlay(trustTier))
        {
            if (value is null)
            {
                result.Remove(name);
            }
            else
            {
                result[name] = value;
            }
        }

        return result;
    }

    private static bool HasUserInfoCredential(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && !string.IsNullOrEmpty(uri.UserInfo);
}

/// <summary>
/// Launch-time authority for Host outbound HTTP routing. The captured proxy,
/// child environment, and configured direct routes are immutable; current Host
/// listeners may add scope-bound exact self routes after bind. The policy wraps
/// .NET's proxy implementation rather than parsing proxy environment or
/// <c>NO_PROXY</c> itself.
/// </summary>
public sealed class HttpEgressPolicy
{
    private static readonly Lazy<HttpEgressPolicy> Shared = new(
        static () => CaptureDefault(),
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Gets the process-long fallback snapshot for direct library consumers.
    /// Published Hosts inject the snapshot captured before composition mount.
    /// </summary>
    public static HttpEgressPolicy SharedDefault => Shared.Value;

    private readonly IWebProxy _proxy;
    private readonly IReadOnlyList<HttpEgressDirectRoute> _selfRoutes;
    private readonly IReadOnlyList<HttpEgressDirectRoute> _explicitDirectRoutes;
    private readonly Lock _dynamicSelfRouteGate = new();
    private readonly HashSet<HttpEgressDirectRoute> _dynamicSelfRoutes = [];

    private HttpEgressPolicy(
        IWebProxy proxy,
        IReadOnlyList<HttpEgressDirectRoute> selfRoutes,
        IReadOnlyList<HttpEgressDirectRoute> explicitDirectRoutes,
        HttpChildEnvironmentPolicy childEnvironment,
        IReadOnlyList<HttpEgressDiagnostic> diagnostics)
    {
        _proxy = proxy;
        _selfRoutes = selfRoutes;
        _explicitDirectRoutes = explicitDirectRoutes;
        ChildEnvironment = childEnvironment;
        Diagnostics = diagnostics;
    }

    /// <summary>
    /// Captures the process's current <see cref="HttpClient.DefaultProxy"/> once.
    /// On Windows and macOS this intentionally preserves .NET's native system
    /// proxy behavior when no proxy environment variable overrides it.
    /// </summary>
    public static HttpEgressPolicy CaptureDefault(
        IEnumerable<HttpEgressDirectRoute>? selfRoutes = null,
        IEnumerable<HttpEgressDirectRoute>? explicitDirectRoutes = null,
        InteractiveShellProxyDisposition interactiveShellProxy = InteractiveShellProxyDisposition.Inherit)
        => Capture(
            HttpClient.DefaultProxy,
            selfRoutes,
            explicitDirectRoutes,
            SnapshotEnvironment(),
            interactiveShellProxy);

    /// <summary>Captures an explicit proxy authority, primarily for isolated hosts and tests.</summary>
    public static HttpEgressPolicy Capture(
        IWebProxy proxy,
        IEnumerable<HttpEgressDirectRoute>? selfRoutes = null,
        IEnumerable<HttpEgressDirectRoute>? explicitDirectRoutes = null,
        IReadOnlyDictionary<string, string>? environment = null,
        InteractiveShellProxyDisposition interactiveShellProxy = InteractiveShellProxyDisposition.Inherit,
        bool? environmentNamesCaseInsensitive = null)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        var caseInsensitive = environmentNamesCaseInsensitive ?? OperatingSystem.IsWindows();
        var captured = CaptureProxyEnvironment(environment ?? SnapshotEnvironment(), caseInsensitive);
        var diagnostics = captured
            .Where(pair => Uri.TryCreate(pair.Value, UriKind.Absolute, out var uri)
                && !string.IsNullOrEmpty(uri.UserInfo))
            .Select(pair => new HttpEgressDiagnostic(
                pair.Key,
                null,
                null,
                "credentialed-proxy-available"))
            .ToArray();
        return new HttpEgressPolicy(
            proxy,
            Array.AsReadOnly((selfRoutes ?? []).ToArray()),
            Array.AsReadOnly((explicitDirectRoutes ?? []).ToArray()),
            new HttpChildEnvironmentPolicy(
                captured,
                interactiveShellProxy,
                caseInsensitive,
                Array.AsReadOnly(diagnostics)),
            Array.AsReadOnly(diagnostics));
    }

    /// <summary>Gets the captured proxy authority used by Host-owned handlers.</summary>
    public IWebProxy Proxy => _proxy;

    /// <summary>Gets the child-process environment policy derived from the same launch snapshot.</summary>
    public HttpChildEnvironmentPolicy ChildEnvironment { get; }

    /// <summary>Gets secret-free launch diagnostics.</summary>
    public IReadOnlyList<HttpEgressDiagnostic> Diagnostics { get; }

    /// <summary>Returns the secret-free route disposition for one channel and destination.</summary>
    public HttpEgressRoute RouteFor(HttpEgressChannel channel, Uri destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.IsAbsoluteUri)
        {
            throw new ArgumentException("The HTTP egress destination must be absolute.", nameof(destination));
        }

        if (IsLoopback(destination.Host))
        {
            return new(HttpEgressRouteKind.Direct, HttpEgressRouteReason.Loopback);
        }

        if (_selfRoutes.Any(route => route.Matches(channel, destination))
            || MatchesDynamicSelfRoute(channel, destination))
        {
            return new(HttpEgressRouteKind.Direct, HttpEgressRouteReason.SelfRoute);
        }

        if (_explicitDirectRoutes.Any(route => route.Matches(channel, destination)))
        {
            return new(HttpEgressRouteKind.Direct, HttpEgressRouteReason.ExplicitDirect);
        }

        if (_proxy.IsBypassed(destination))
        {
            return new(HttpEgressRouteKind.Direct, HttpEgressRouteReason.DelegateDirect);
        }

        var selected = _proxy.GetProxy(destination);
        return selected is null || SameAuthority(selected, destination)
            ? new(HttpEgressRouteKind.Direct, HttpEgressRouteReason.DelegateDirect)
            : new(HttpEgressRouteKind.Proxy, HttpEgressRouteReason.DelegateProxy);
    }

    internal IDisposable RegisterSelfRoute(HttpEgressDirectRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        lock (_dynamicSelfRouteGate)
        {
            _dynamicSelfRoutes.Add(route);
        }

        return new SelfRouteRegistration(this, route);
    }

    private bool MatchesDynamicSelfRoute(HttpEgressChannel channel, Uri destination)
    {
        lock (_dynamicSelfRouteGate)
        {
            return _dynamicSelfRoutes.Any(route => route.Matches(channel, destination));
        }
    }

    private void RemoveSelfRoute(HttpEgressDirectRoute route)
    {
        lock (_dynamicSelfRouteGate)
        {
            _dynamicSelfRoutes.Remove(route);
        }
    }

    private static IReadOnlyDictionary<string, string> CaptureProxyEnvironment(
        IReadOnlyDictionary<string, string> environment,
        bool caseInsensitive)
    {
        var comparer = caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var captured = new Dictionary<string, string>(comparer);
        foreach (var (name, value) in environment)
        {
            if (HttpProxyEnvironment.IsProxyVariable(name))
            {
                captured[name] = value;
            }
        }

        return captured;
    }

    private static IReadOnlyDictionary<string, string> SnapshotEnvironment()
    {
        var result = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value)
            {
                result[name] = value;
            }
        }

        return result;
    }

    /// <summary>Determines whether the host name or literal IP address is a loopback destination.</summary>
    public static bool IsLoopback(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var normalized = host.Trim('[', ']').TrimEnd('.');
        if (string.Equals(normalized, "localhost", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(normalized, out var address)
            && (IPAddress.IsLoopback(address)
                || address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4()));
    }

    private static bool SameAuthority(Uri left, Uri right)
        => string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase)
            && left.Port == right.Port;

    private sealed class SelfRouteRegistration(HttpEgressPolicy owner, HttpEgressDirectRoute route)
        : IDisposable
    {
        private HttpEgressPolicy? _owner = owner;

        public void Dispose()
            => Interlocked.Exchange(ref _owner, null)?.RemoveSelfRoute(route);
    }
}

/// <summary>Creates Host outbound clients while retaining shared handler ownership.</summary>
public interface IHttpEgressClientFactory
{
    /// <summary>Gets the launch-time child-environment policy sharing this authority.</summary>
    HttpChildEnvironmentPolicy ChildEnvironment { get; }

    /// <summary>
    /// Registers one exact current-Host authority as a direct self route until the
    /// returned scope is disposed.
    /// </summary>
    IDisposable RegisterSelfRoute(HttpEgressDirectRoute route);

    /// <summary>Creates a caller-owned client for an explicitly inventoried channel.</summary>
    HttpClient CreateClient(HttpEgressChannel channel, bool allowAutoRedirect = true);

    /// <summary>
    /// 创建 host 白名单门控的出站 client（v0.24 #462 能力门面）：请求目标与重定向
    /// 链上每一跳都过 <paramref name="allow"/>；未放行目标抛
    /// <see cref="HttpEgressDeniedException"/>，不会发出请求。
    /// <para>
    /// 跟随重定向（默认）：跳到另一个源（scheme/host/port 任一变化）时，下一跳只保留
    /// 无凭据语义的标准请求头（<c>Accept</c>/<c>Accept-Charset</c>/<c>Accept-Encoding</c>/
    /// <c>Accept-Language</c>/<c>User-Agent</c>/<c>Cache-Control</c>/<c>Pragma</c>），其余
    /// 请求头（含全部凭据头与插件自定义头）一律不复制；同源跳转保留原请求头。
    /// </para>
    /// </summary>
    /// <param name="channel">出站通道。</param>
    /// <param name="allow">目标 URI 放行谓词（每次请求与每次重定向前调用）。</param>
    HttpClient CreateScopedClient(HttpEgressChannel channel, Func<Uri, bool> allow);

    /// <summary>
    /// 创建 host 白名单门控的出站 client，并可选关闭重定向跟随（#1099）。
    /// <para>
    /// <paramref name="followRedirects"/> 为 <see langword="true"/> 时等价于
    /// <see cref="CreateScopedClient(HttpEgressChannel, Func{Uri, Boolean})"/>；为
    /// <see langword="false"/> 时只发一跳：首个请求仍先过 <paramref name="allow"/>，
    /// 3xx 响应原样返回调用方，绝不发出第二跳。携带凭据的出站应使用这一形态，
    /// 否则重定向会把凭据交给另一跳的目的地。
    /// </para>
    /// <para>
    /// 默认实现只支持跟随形态，<paramref name="followRedirects"/> 为
    /// <see langword="false"/> 时抛 <see cref="NotSupportedException"/>（fail-closed）：
    /// 实现者不能静默退化成跟随，那会重新打开凭据外泄面。
    /// </para>
    /// </summary>
    /// <param name="channel">出站通道。</param>
    /// <param name="allow">目标 URI 放行谓词（发出前调用）。</param>
    /// <param name="followRedirects">是否跟随重定向。</param>
    HttpClient CreateScopedClient(
        HttpEgressChannel channel, Func<Uri, bool> allow, bool followRedirects)
        => followRedirects
            ? CreateScopedClient(channel, allow)
            : throw new NotSupportedException(
                "this egress client factory cannot disable redirect following");

    /// <summary>
    /// Creates an outbound client whose every hop resolves DNS explicitly, refuses
    /// non-public IP destinations unless explicitly permitted by
    /// <paramref name="allowLoopbackOrigin"/>, pins the TCP socket to the validated
    /// address, requires a direct egress route, and disables auto-redirects and cookies.
    /// </summary>
    HttpClient CreatePinnedClient(
        HttpEgressChannel channel,
        Func<Uri, bool>? allowLoopbackOrigin = null)
        => throw new NotSupportedException(
            "this egress client factory does not support DNS-pinned clients");

    /// <summary>Returns the secret-free route disposition for diagnostics and SDK adapters.</summary>
    HttpEgressRoute RouteFor(HttpEgressChannel channel, Uri destination);
}
