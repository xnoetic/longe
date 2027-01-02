using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Longe.Core;

// D-10 reuse provenance (xnoetic/longe#330):
// Adapted from `xnoetic/longe-legacy` commit `7d9f6a6` (`runtime/reuse/src/Longe.Http`:
// `WebFetchTransport.cs`, `HttpEgressClientFactory.cs`, `HttpEgressPolicy.cs`).
// Graduated directly into `Longe.Core` with zero compile/project reference into `runtime/reuse/`
// to satisfy `build/check-host-isolation.py` while keeping `runtime/reuse/` untouched for `check-reuse.py`.
// Key adaptations for M15 R-79..R-81:
//   1. Single-decision route selection (`AppEgressPolicy.RouteFor`): loopback origins ALWAYS go direct;
//      non-loopback HTTPS origins choose either pinned Direct or fixed-proxy CONNECT tunnel once.
//   2. Direct route pins the DNS answer set once, validates EVERY resolved address against
//      `PublicAddress` (public-only for HTTPS domains; pure-loopback-only for allowed dev loopback),
//      and pins TCP connections via `ConnectCallback` + native peer `IPEndPoint` verification.
//   3. Proxy route binds a `FixedSingleProxy` (`IsBypassed` always false) so proxy failure raises
//      `NETWORK_PROXY_FAILED` and NEVER downgrades to direct; TLS validation stays strictly enabled.
//   4. Isolated cookieless, non-redirecting per-request `SocketsHttpHandler` + `ScopedOriginGuard`
//      (adapted from `ScopedEgressHandler` with `followRedirects: false`), bounded 1 MiB streaming
//      response cap, closed JSON/text media-type check, closed response header allowlist, and
//      accurate error classification (`NETWORK_CERT_INVALID`, `NETWORK_PROXY_FAILED`,
//      `NETWORK_ADDRESS_REFUSED`, `NETWORK_REDIRECT_REFUSED`, `NETWORK_TIMEOUT`, `NETWORK_CANCELLED`, etc.).

/// <summary>Structured, secret-free transport refusal thrown by <see cref="AppNetworkClient"/>.</summary>
public sealed class AppNetworkTransportException(string code, string route, string detail) : Exception(code)
{
    public string Code { get; } = code;
    public string Route { get; } = route;
    public string Detail { get; } = detail;
}

/// <summary>Single routing decision for one outbound request.</summary>
public readonly record struct AppEgressRoute(NetworkRouteKind Kind, Uri? ProxyUri)
{
    public string Name => Kind == NetworkRouteKind.Proxy ? "proxy" : "direct";
}

/// <summary>R-80. Single-decision proxy/direct router for application proxied requests.</summary>
public sealed class AppEgressPolicy
{
    private readonly Func<Uri, Uri?> _proxySelector;

    private AppEgressPolicy(Func<Uri, Uri?> proxySelector) => _proxySelector = proxySelector;

    /// <summary>Captures the process/system default proxy authority.</summary>
    public static AppEgressPolicy SystemDefault() => new(SelectFromSystemProxy);

    /// <summary>Creates a deterministic policy with no proxy (always direct).</summary>
    public static AppEgressPolicy DirectOnly() => new(_ => null);

    /// <summary>Creates a deterministic policy routing non-loopback destinations through a fixed proxy URI.</summary>
    public static AppEgressPolicy FixedProxy(Uri? proxyUri) => new(_ => proxyUri);

    /// <summary>R-80. Decides once whether this destination goes direct or through a fixed proxy.
    /// Loopback origins ALWAYS go direct and never consult the system proxy.</summary>
    public AppEgressRoute RouteFor(Uri destination, bool isLoopback)
    {
        if (isLoopback) return new AppEgressRoute(NetworkRouteKind.Direct, null);
        Uri? chosen;
        try
        {
            chosen = _proxySelector(destination);
        }
        catch
        {
            return new AppEgressRoute(NetworkRouteKind.Proxy, null);
        }
        if (chosen == null ||
            (string.Equals(chosen.Scheme, destination.Scheme, StringComparison.OrdinalIgnoreCase) &&
             string.Equals(chosen.Host, destination.Host, StringComparison.OrdinalIgnoreCase) &&
             chosen.Port == destination.Port))
        {
            return new AppEgressRoute(NetworkRouteKind.Direct, null);
        }
        return new AppEgressRoute(NetworkRouteKind.Proxy, chosen);
    }

    private static Uri? SelectFromSystemProxy(Uri destination)
    {
        var proxy = HttpClient.DefaultProxy;
        if (proxy == null || proxy.IsBypassed(destination)) return null;
        return proxy.GetProxy(destination);
    }
}

internal sealed record AppEgressConnection(Stream Stream, IPEndPoint Peer);

/// <summary>DNS/TCP/TLS boundary for <see cref="AppNetworkClient"/>. Tests may override DNS/socket I/O
/// or supply an ephemeral test CA trust root (never skipping certificate validation).</summary>
internal class AppEgressNetwork
{
    internal virtual async ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellation)
        => await Dns.GetHostAddressesAsync(host, cancellation).ConfigureAwait(false);

    internal virtual async ValueTask<AppEgressConnection> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellation)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endpoint, cancellation).ConfigureAwait(false);
            var peer = socket.RemoteEndPoint as IPEndPoint
                ?? throw new AppNetworkTransportException("NETWORK_ADDRESS_REFUSED", "direct", "missing_peer_endpoint");
            return new AppEgressConnection(new NetworkStream(socket, ownsSocket: true), peer);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>R-80. Returns true when <paramref name="address"/> is a standard transparent TUN Fake-IP
    /// currently routed out through an active local virtual L3 tunnel interface (zero wire packets).</summary>
    internal virtual bool IsActiveTunFakeIp(IPAddress address)
    {
        if (!AppPublicAddress.IsTunFakeIpCandidate(address)) return false;
        var localSource = ProbeEgressLocalAddress(address);
        if (localSource == null) return false;
        var interfaces = CaptureLocalInterfaces();
        return TunFakeIpPolicy.IsAdmittedTunFakeIp(address, localSource, interfaces);
    }

    private static IPAddress? ProbeEgressLocalAddress(IPAddress target)
    {
        try
        {
            // Unconnected UDP Connect() performs a synchronous kernel route-table lookup with zero wire packets.
            using var socket = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(target, 443);
            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch
        {
            return null;
        }
    }

    private static LocalInterfaceInfo[] CaptureLocalInterfaces()
    {
        try
        {
            var result = new List<LocalInterfaceInfo>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    var unicast = ni.GetIPProperties().UnicastAddresses
                        .Select(u => u.Address)
                        .Where(a => a != null)
                        .ToArray();
                    byte[] mac;
                    try { mac = ni.GetPhysicalAddress().GetAddressBytes(); }
                    catch { mac = []; }
                    result.Add(new LocalInterfaceInfo(ni.NetworkInterfaceType, ni.OperationalStatus, mac, unicast));
                }
                catch
                {
                    // Skip transient or unreadable interfaces; fail closed if the egress NIC cannot be verified.
                }
            }
            return [.. result];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>Test-only custom CA trust store for real X.509 chain &amp; hostname verification against
    /// ephemeral local HTTPS servers. Always <see langword="null"/> in production so the OS trust store is used.</summary>
    internal virtual X509Certificate2Collection? AdditionalTestTrustRoots => null;
}

internal sealed record AppNetworkSendResult(AppNetworkResponse Response, string Route);

internal sealed record IssuerHttpResult(int Status, string Body, string Route, string? SsoHeader = null);

/// <summary>R-79, R-80, R-114. Isolated, cookieless, non-redirecting single-hop HTTP/HTTPS client for Longe-proxied
/// application requests and trusted issuer token exchange.</summary>
internal sealed class AppNetworkClient(
    AppEgressPolicy policy,
    AppEgressNetwork network,
    Func<string, string?>? devOriginRewrite = null)
{
    internal const string FixedUserAgent = "Longe-AppProxy/1.0";
    internal static readonly AppNetworkClient Default = new(AppEgressPolicy.SystemDefault(), new AppEgressNetwork());

    internal async Task<AppNetworkSendResult> SendAsync(
        NetworkDestination destination,
        string normalizedPath,
        string encodedQuery,
        string method,
        byte[]? bodyBytes,
        string? bodyContentType,
        NetworkLimits limits,
        TimeSpan timeout,
        CancellationToken lifecycleToken,
        string? authorizationBearer = null,
        Func<string, IReadOnlyList<(string Name, string Value)>, bool>? echoGuard = null,
        bool intercept401ForRefresh = false,
        string? ifNoneMatch = null,
        bool isGitHubApiDestination = false)
    {
        var wireOrigin = devOriginRewrite?.Invoke(destination.Origin) ?? destination.Origin;
        var isLoopback = AppNetworkPolicy.IsLoopbackOrigin(wireOrigin);
        var fullTarget = string.IsNullOrEmpty(encodedQuery)
            ? wireOrigin + normalizedPath
            : wireOrigin + normalizedPath + "?" + encodedQuery;
        if (!Uri.TryCreate(fullTarget, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") ||
            (!isLoopback && !string.Equals(uri.Scheme, "https", StringComparison.Ordinal)) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new AppNetworkTransportException("NETWORK_ADDRESS_REFUSED", "direct", "invalid_target_uri");
        }

        lifecycleToken.ThrowIfCancellationRequested();

        // Linearization point (R-80): decide direct vs proxy exactly once for this request.
        var route = policy.RouteFor(uri, isLoopback);
        if (route.Kind == NetworkRouteKind.Proxy && (isLoopback || !string.Equals(uri.Scheme, "https", StringComparison.Ordinal)))
        {
            throw new AppNetworkTransportException("NETWORK_ADDRESS_REFUSED", route.Name, "proxy_disallowed_for_origin");
        }
        if (route.Kind == NetworkRouteKind.Proxy && route.ProxyUri == null)
        {
            throw new AppNetworkTransportException("NETWORK_PROXY_FAILED", "proxy", "invalid_proxy_configuration");
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(lifecycleToken, timeoutCts.Token);
        var token = linkedCts.Token;

        SocketsHttpHandler? socketsHandler = null;
        try
        {
            socketsHandler = route.Kind == NetworkRouteKind.Direct
                ? await CreateDirectHandlerAsync(uri, isLoopback, token).ConfigureAwait(false)
                : CreateProxyHandler(route.ProxyUri!);

            ConfigureTls(socketsHandler, network.AdditionalTestTrustRoots);

            using var guarded = new ScopedOriginGuard(uri, socketsHandler);
            using var invoker = new HttpMessageInvoker(guarded, disposeHandler: false);
            using var outbound = new HttpRequestMessage(new HttpMethod(method), uri)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            // R-80, R-114: isolated, cookieless, identity-free outbound request with fixed User-Agent; no custom app headers.
            // R-85: when an account slot is active, Longe blind-injects ONLY the audience-scoped access token.
            outbound.Headers.Clear();
            outbound.Headers.TryAddWithoutValidation("User-Agent", FixedUserAgent);
            if (isGitHubApiDestination)
            {
                outbound.Headers.TryAddWithoutValidation("Accept", WellKnownAccountProviders.GitHubAcceptHeader);
                outbound.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", WellKnownAccountProviders.GitHubApiVersion);
            }
            else
            {
                outbound.Headers.TryAddWithoutValidation("Accept", "application/json, text/*;q=0.9");
            }
            if (!string.IsNullOrEmpty(ifNoneMatch))
            {
                outbound.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            }
            if (!string.IsNullOrEmpty(authorizationBearer))
            {
                outbound.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authorizationBearer);
            }
            if (bodyBytes is not null)
            {
                var content = new ByteArrayContent(bodyBytes);
                content.Headers.ContentType = new MediaTypeHeaderValue(bodyContentType ?? "application/json")
                {
                    CharSet = "utf-8",
                };
                outbound.Content = content;
            }

            using var response = await invoker.SendAsync(outbound, token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var hasLocation = response.Headers.Location != null ||
                response.Headers.Contains("Location");

            // R-80: never follow redirects.
            if (AppNetworkPolicy.IsRedirectStatus(status, hasLocation))
            {
                throw new AppNetworkTransportException("NETWORK_REDIRECT_REFUSED", route.Name, $"status_{status}");
            }

            // R-86: an initial authenticated 401 triggers Host single-flight token refresh (even when the
            // upstream RFC 6750 401 response has an empty body and omits Content-Type); this response is never delivered.
            if (intercept401ForRefresh && status == 401 && !string.IsNullOrEmpty(authorizationBearer))
            {
                return new AppNetworkSendResult(new AppNetworkResponse(401, "", new Dictionary<string, string>()), route.Name);
            }

            var hadIfNoneMatch = !string.IsNullOrEmpty(ifNoneMatch);
            var rawContentType = response.Content.Headers.ContentType?.ToString();
            var mediaType = AppNetworkPolicy.NormalizeMediaType(rawContentType);
            // R-80, R-114: Reject disallowed non-204 media types before streaming body bytes; allow 304 pre-check
            // ONLY when the request actually sent If-None-Match (non-empty 304 is still rejected below).
            if (status != 204 && !(status == 304 && hadIfNoneMatch) &&
                !AppNetworkPolicy.AllowedContentType(status, 1, mediaType, hadIfNoneMatch))
            {
                throw new AppNetworkTransportException("NETWORK_CONTENT_TYPE_REFUSED", route.Name,
                    string.IsNullOrEmpty(mediaType) ? "missing_content_type" : mediaType);
            }
            if (response.Content.Headers.ContentLength is { } advertised && advertised > limits.MaxResponseBytes)
            {
                throw new AppNetworkTransportException("NETWORK_RESPONSE_TOO_LARGE", route.Name, "content_length_exceeded");
            }

            var responseBytes = await ReadBoundedAsync(response.Content, limits.MaxResponseBytes, route.Name, token)
                .ConfigureAwait(false);

            var verdict = AppNetworkPolicy.EvaluateResponse(limits, status, hasLocation, mediaType, responseBytes.Length, timedOut: false, hadIfNoneMatch);
            if (verdict.Status is null)
            {
                throw new AppNetworkTransportException(verdict.Code, route.Name, verdict.Code);
            }

            var rawHeaders = CollectRawHeaders(response);
            var text = Encoding.UTF8.GetString(responseBytes);
            // R-85, R-114: discard entire response (including 304) if current access token or master refresh token echoes in body OR ANY response header!
            if (echoGuard != null && echoGuard(text, rawHeaders))
            {
                throw new AppNetworkTransportException("ACCOUNT_TOKEN_ECHO_REFUSED", route.Name, "token_echo_detected");
            }
            var responseHeaders = ExtractClosedHeaders(rawHeaders);
            return new AppNetworkSendResult(new AppNetworkResponse(status, text, responseHeaders), route.Name);
        }
        catch (AppNetworkTransportException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            if (lifecycleToken.IsCancellationRequested)
                throw new AppNetworkTransportException("NETWORK_CANCELLED", route.Name, "cancelled");
            throw new AppNetworkTransportException("NETWORK_TIMEOUT", route.Name, "timeout");
        }
        catch (Exception ex)
        {
            throw ClassifyTransportError(ex, route);
        }
        finally
        {
            socketsHandler?.Dispose();
        }
    }

    private async Task<SocketsHttpHandler> CreateDirectHandlerAsync(Uri uri, bool isLoopback, CancellationToken token)
    {
        var isIpLiteral = IPAddress.TryParse(uri.IdnHost, out var literal);
        IPAddress[] addresses;
        try
        {
            addresses = isIpLiteral
                ? [literal!]
                : await network.ResolveAsync(uri.IdnHost, token).ConfigureAwait(false);
            addresses = addresses.Select(a => a.AddressFamily == AddressFamily.InterNetworkV6
                ? new IPAddress(a.GetAddressBytes(), a.ScopeId)
                : new IPAddress(a.GetAddressBytes())).ToArray();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            throw new AppNetworkTransportException("NETWORK_UNREACHABLE", "direct", "dns_failed");
        }

        if (addresses.Length == 0)
        {
            throw new AppNetworkTransportException("NETWORK_ADDRESS_REFUSED", "direct", "empty_dns");
        }

        var allowTunFakeIp = !isLoopback && !isIpLiteral && string.Equals(uri.Scheme, "https", StringComparison.Ordinal);
        var admitted = isLoopback
            ? addresses.All(AppPublicAddress.IsPureLoopback)
            : addresses.All(a => AppPublicAddress.IsPublic(a) || (allowTunFakeIp && network.IsActiveTunFakeIp(a)));
        if (!admitted)
        {
            throw new AppNetworkTransportException("NETWORK_ADDRESS_REFUSED", "direct", "non_admitted_ip");
        }

        var pinned = addresses.Distinct().ToArray();
        return new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            Credentials = null,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseDrainSize = 0,
            ResponseDrainTimeout = TimeSpan.Zero,
            ConnectCallback = async (context, ct) =>
            {
                if (!string.Equals(context.DnsEndPoint.Host, uri.IdnHost, StringComparison.OrdinalIgnoreCase)
                    || context.DnsEndPoint.Port != uri.Port)
                {
                    throw new AppNetworkTransportException("NETWORK_ADDRESS_REFUSED", "direct", "connect_target_mismatch");
                }

                Exception? lastSocketError = null;
                foreach (var address in pinned)
                {
                    AppEgressConnection conn;
                    try
                    {
                        conn = await network.ConnectAsync(new IPEndPoint(address, uri.Port), ct).ConfigureAwait(false);
                    }
                    catch (SocketException sockErr)
                    {
                        lastSocketError = sockErr;
                        continue;
                    }
                    if (!conn.Peer.Address.Equals(address) || conn.Peer.Port != uri.Port)
                    {
                        await conn.Stream.DisposeAsync().ConfigureAwait(false);
                        throw new AppNetworkTransportException("NETWORK_ADDRESS_REFUSED", "direct", "peer_endpoint_mismatch");
                    }
                    return conn.Stream;
                }
                throw new AppNetworkTransportException("NETWORK_UNREACHABLE", "direct",
                    lastSocketError is SocketException se ? $"socket_{se.SocketErrorCode}" : "connect_failed");
            },
        };
    }

    private static SocketsHttpHandler CreateProxyHandler(Uri proxyUri) => new()
    {
        UseProxy = true,
        Proxy = new FixedSingleProxy(proxyUri),
        UseCookies = false,
        Credentials = null,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        MaxResponseDrainSize = 0,
        ResponseDrainTimeout = TimeSpan.Zero,
    };

    private static void ConfigureTls(SocketsHttpHandler handler, X509Certificate2Collection? testTrustRoots)
    {
        if (testTrustRoots is null || testTrustRoots.Count == 0) return;
        // Real X.509 chain & hostname validation against the ephemeral test CA only; never skips validation.
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
        };
        policy.CustomTrustStore.AddRange(testTrustRoots);
        handler.SslOptions = new SslClientAuthenticationOptions
        {
            CertificateChainPolicy = policy,
        };
    }

    private static async Task<byte[]> ReadBoundedAsync(
        HttpContent content, int maxBytes, string routeName, CancellationToken token)
    {
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
            if (read == 0) return buffer.ToArray();
            if (buffer.Length + read > maxBytes)
            {
                throw new AppNetworkTransportException("NETWORK_RESPONSE_TOO_LARGE", routeName, "body_exceeded");
            }
            buffer.Write(chunk, 0, read);
        }
    }

    /// <summary>R-83, R-84, R-112. Single-hop, non-redirecting, pinned-DNS / fixed-proxy HTTP client strictly
    /// for <see cref="TokenExchangeClient"/> calls to an <c>issuer</c> (discovery, device auth, token, userinfo, revocation).</summary>
    internal async Task<IssuerHttpResult> SendIssuerHttpAsync(
        Uri uri,
        bool isLoopback,
        HttpMethod method,
        IReadOnlyList<KeyValuePair<string, string>>? formFields,
        string? bearerToken,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        IReadOnlyList<(string Name, string Value)>? extraHeaders = null)
    {
        if (devOriginRewrite != null)
        {
            var canonicalOrigin = $"{uri.Scheme}://{uri.Authority}";
            var mapped = devOriginRewrite(canonicalOrigin);
            if (!string.IsNullOrEmpty(mapped) && AppNetworkPolicy.IsLoopbackOrigin(mapped))
            {
                uri = new Uri(mapped + uri.PathAndQuery);
                isLoopback = true;
            }
        }
        if (uri.Scheme is not ("https" or "http") ||
            (!isLoopback && !string.Equals(uri.Scheme, "https", StringComparison.Ordinal)) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new AppNetworkTransportException("NETWORK_ADDRESS_REFUSED", "direct", "invalid_issuer_uri");
        }

        var route = policy.RouteFor(uri, isLoopback);
        if (route.Kind == NetworkRouteKind.Proxy && (isLoopback || !string.Equals(uri.Scheme, "https", StringComparison.Ordinal)))
            throw new AppNetworkTransportException("NETWORK_ADDRESS_REFUSED", route.Name, "proxy_disallowed_for_issuer");
        if (route.Kind == NetworkRouteKind.Proxy && route.ProxyUri == null)
            throw new AppNetworkTransportException("NETWORK_PROXY_FAILED", "proxy", "invalid_proxy_configuration");

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var token = linkedCts.Token;

        SocketsHttpHandler? socketsHandler = null;
        try
        {
            socketsHandler = route.Kind == NetworkRouteKind.Direct
                ? await CreateDirectHandlerAsync(uri, isLoopback, token).ConfigureAwait(false)
                : CreateProxyHandler(route.ProxyUri!);
            ConfigureTls(socketsHandler, network.AdditionalTestTrustRoots);

            using var guarded = new ScopedOriginGuard(uri, socketsHandler);
            using var invoker = new HttpMessageInvoker(guarded, disposeHandler: false);
            using var outbound = new HttpRequestMessage(method, uri)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            outbound.Headers.Clear();
            outbound.Headers.TryAddWithoutValidation("User-Agent", FixedUserAgent);
            var hasAccept = extraHeaders != null && extraHeaders.Any(h => string.Equals(h.Name, "Accept", StringComparison.OrdinalIgnoreCase));
            if (!hasAccept) outbound.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (extraHeaders != null)
            {
                foreach (var (name, value) in extraHeaders)
                    outbound.Headers.TryAddWithoutValidation(name, value);
            }
            if (!string.IsNullOrEmpty(bearerToken))
                outbound.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            if (formFields != null)
                outbound.Content = new FormUrlEncodedContent(formFields);

            using var response = await invoker.SendAsync(outbound, token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var hasLocation = response.Headers.Location != null || response.Headers.Contains("Location");
            if (AppNetworkPolicy.IsRedirectStatus(status, hasLocation))
                throw new AppNetworkTransportException("NETWORK_REDIRECT_REFUSED", route.Name, $"status_{status}");

            var ssoHeader = response.Headers.TryGetValues("X-GitHub-SSO", out var ssoVals)
                ? string.Join(", ", ssoVals) : null;
            var bytes = await ReadBoundedAsync(response.Content, AppNetworkPolicy.DefaultMaxResponseBytes, route.Name, token)
                .ConfigureAwait(false);
            return new IssuerHttpResult(status, Encoding.UTF8.GetString(bytes), route.Name, ssoHeader);
        }
        catch (AppNetworkTransportException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
                throw new AppNetworkTransportException("NETWORK_CANCELLED", route.Name, "cancelled");
            throw new AppNetworkTransportException("NETWORK_TIMEOUT", route.Name, "timeout");
        }
        catch (Exception ex)
        {
            throw ClassifyTransportError(ex, route);
        }
        finally
        {
            socketsHandler?.Dispose();
        }
    }

    private static List<(string Name, string Value)> CollectRawHeaders(HttpResponseMessage response)
    {
        var raw = new List<(string Name, string Value)>();
        foreach (var h in response.Headers)
            raw.Add((h.Key, string.Join(", ", h.Value)));
        foreach (var h in response.Content.Headers)
            raw.Add((h.Key, string.Join(", ", h.Value)));
        return raw;
    }

    private static Dictionary<string, string> ExtractClosedHeaders(IReadOnlyList<(string Name, string Value)> raw)
    {
        var filtered = AppNetworkPolicy.FilterResponseHeaders(raw);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in filtered)
        {
            result[name] = result.TryGetValue(name, out var prev) ? prev + ", " + value : value;
        }
        return result;
    }

    private static AppNetworkTransportException ClassifyTransportError(Exception error, AppEgressRoute route)
    {
        for (var cur = error; cur != null; cur = cur.InnerException)
        {
            if (cur is AppNetworkTransportException already) return already;
            if (cur is AuthenticationException)
                return new AppNetworkTransportException("NETWORK_CERT_INVALID", route.Name, "tls_validation_failed");
            if (cur is HttpRequestException hre && hre.HttpRequestError == HttpRequestError.SecureConnectionError)
                return new AppNetworkTransportException("NETWORK_CERT_INVALID", route.Name, "tls_handshake_failed");
        }
        if (route.Kind == NetworkRouteKind.Proxy)
        {
            return new AppNetworkTransportException("NETWORK_PROXY_FAILED", "proxy", "proxy_connect_or_tunnel_failed");
        }
        return new AppNetworkTransportException("NETWORK_UNREACHABLE", route.Name, "transport_error");
    }

    /// <summary>R-80. Always returns the single chosen proxy URI and NEVER bypasses to direct.</summary>
    private sealed class FixedSingleProxy(Uri proxyUri) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri? GetProxy(Uri destination) => proxyUri;
        public bool IsBypassed(Uri host) => false;
    }

    /// <summary>D-10 adaptation of <c>ScopedEgressHandler</c> (<c>followRedirects: false</c>): verifies
    /// exact destination origin and normalized path immediately prior to send and never follows redirects.</summary>
    private sealed class ScopedOriginGuard(Uri expectedUri, HttpMessageHandler inner) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _inner = new(inner, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var actual = request.RequestUri;
            if (actual == null ||
                !string.Equals(actual.Scheme, expectedUri.Scheme, StringComparison.Ordinal) ||
                !string.Equals(actual.Authority, expectedUri.Authority, StringComparison.Ordinal) ||
                !string.Equals(actual.AbsolutePath, expectedUri.AbsolutePath, StringComparison.Ordinal))
            {
                throw new AppNetworkTransportException("NETWORK_ADDRESS_REFUSED", "direct", "scoped_uri_mismatch");
            }
            return _inner.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>D-10 adaptation of <c>PublicAddress</c> from <c>runtime/reuse/src/Longe.Http/WebFetchTransport.cs</c>.
/// Conservatively rejects loopback, private, link-local, CGNAT, multicast, documentation, and reserved ranges.</summary>
internal static class AppPublicAddress
{
    private static readonly (IPAddress Network, int Prefix)[] DeniedV4 =
    [
        (IPAddress.Parse("0.0.0.0"), 8), (IPAddress.Parse("10.0.0.0"), 8),
        (IPAddress.Parse("100.64.0.0"), 10), (IPAddress.Parse("127.0.0.0"), 8),
        (IPAddress.Parse("169.254.0.0"), 16), (IPAddress.Parse("172.16.0.0"), 12),
        (IPAddress.Parse("192.0.0.0"), 24), (IPAddress.Parse("192.0.2.0"), 24),
        (IPAddress.Parse("192.88.99.0"), 24), (IPAddress.Parse("192.168.0.0"), 16),
        (IPAddress.Parse("198.18.0.0"), 15), (IPAddress.Parse("198.51.100.0"), 24),
        (IPAddress.Parse("203.0.113.0"), 24), (IPAddress.Parse("224.0.0.0"), 3),
    ];

    private static readonly IPAddress Nat64 = IPAddress.Parse("64:ff9b::");
    private static readonly IPAddress GlobalV6 = IPAddress.Parse("2000::");
    private static readonly IPAddress LinkLocalV4 = IPAddress.Parse("169.254.0.0");
    private static readonly IPAddress UnspecifiedV4 = IPAddress.Parse("0.0.0.0");
    private static readonly IPAddress FakeIpV4 = IPAddress.Parse("198.18.0.0");
    private static readonly IPAddress FakeIpV4Broadcast = IPAddress.Parse("198.19.255.255");
    private static readonly IPAddress FakeIpV6Bench = IPAddress.Parse("2001:2::");
    private static readonly IPAddress FakeIpV6Ula = IPAddress.Parse("fc00::");
    private static readonly (IPAddress Network, int Prefix)[] DeniedV6 =
    [
        (IPAddress.Parse("2001::"), 23), (IPAddress.Parse("2001:db8::"), 32),
        (IPAddress.Parse("2002::"), 16), (IPAddress.Parse("3fff::"), 20),
    ];

    internal static bool IsPublic(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0) return false;
        if (address.IsIPv4MappedToIPv6) return IsPublic(address.MapToIPv4());
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !DeniedV4.Any(range => InPrefix(address, range.Network, range.Prefix));
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (InPrefix(address, Nat64, 96)) return IsPublic(new IPAddress(address.GetAddressBytes()[12..]));
        return InPrefix(address, GlobalV6, 3)
            && !DeniedV6.Any(range => InPrefix(address, range.Network, range.Prefix));
    }

    /// <summary>R-80. Returns true only for addresses inside standard transparent TUN proxy Fake-IP pools
    /// (RFC 2544 <c>198.18.0.0/15</c>, RFC 5180 <c>2001:2::/48</c>, and <c>fc00::/18</c>), excluding
    /// network/broadcast/subnet-router-anycast addresses, scoped IPv6, and IPv4-mapped IPv6.</summary>
    internal static bool IsTunFakeIpCandidate(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.ScopeId != 0 || address.IsIPv4MappedToIPv6) return false;
            if (InPrefix(address, FakeIpV6Bench, 48))
                return !SameAddressBytes(address, FakeIpV6Bench);
            if (InPrefix(address, FakeIpV6Ula, 18))
                return !SameAddressBytes(address, FakeIpV6Ula);
            return false;
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return InPrefix(address, FakeIpV4, 15)
                && !SameAddressBytes(address, FakeIpV4)
                && !SameAddressBytes(address, FakeIpV4Broadcast);
        }
        return false;
    }

    internal static bool IsUsableTunnelSource(IPAddress address)
    {
        if (IsPureLoopback(address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !InPrefix(address, UnspecifiedV4, 8)
                && !InPrefix(address, LinkLocalV4, 16);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv4MappedToIPv6) return false;
            var bytes = address.GetAddressBytes();
            return bytes.Any(b => b != 0);
        }
        return false;
    }

    internal static bool SameAddressBytes(IPAddress a, IPAddress b) =>
        a.AddressFamily == b.AddressFamily && a.GetAddressBytes().AsSpan().SequenceEqual(b.GetAddressBytes());

    internal static bool IsPureLoopback(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.ScopeId != 0) return false;
            return address.IsIPv4MappedToIPv6
                ? IPAddress.IsLoopback(address.MapToIPv4())
                : IPAddress.IsLoopback(address);
        }
        return address.AddressFamily == AddressFamily.InterNetwork && IPAddress.IsLoopback(address);
    }

    private static bool InPrefix(IPAddress address, IPAddress network, int prefix)
    {
        var bytes = address.GetAddressBytes();
        var net = network.GetAddressBytes();
        var full = prefix / 8;
        var bits = prefix % 8;
        return bytes.AsSpan(0, full).SequenceEqual(net.AsSpan(0, full))
            && (bits == 0 || (bytes[full] & (255 << (8 - bits))) == (net[full] & (255 << (8 - bits))));
    }
}

internal sealed record LocalInterfaceInfo(
    NetworkInterfaceType Type,
    OperationalStatus Status,
    byte[] PhysicalAddress,
    IPAddress[] UnicastAddresses);

/// <summary>R-80. Pure, deterministic verifier deciding whether a candidate Fake-IP is routed out through
/// an active local virtual L3 TUN interface (Clash/Mihomo, Surge, sing-box, etc.).</summary>
internal static class TunFakeIpPolicy
{
    // Reject physical and loopback adapters; Windows Wintun uses IF_TYPE_PROP_VIRTUAL (53),
    // which .NET surfaces as (NetworkInterfaceType)53 with an empty physical address.
    private static bool IsPhysicalOrNonTunnelType(NetworkInterfaceType type) => type is
        NetworkInterfaceType.Loopback or
        NetworkInterfaceType.Ethernet or
        NetworkInterfaceType.Ethernet3Megabit or
        NetworkInterfaceType.FastEthernetT or
        NetworkInterfaceType.FastEthernetFx or
        NetworkInterfaceType.GigabitEthernet or
        NetworkInterfaceType.Wireless80211 or
        NetworkInterfaceType.TokenRing or
        NetworkInterfaceType.Fddi or
        NetworkInterfaceType.Atm or
        NetworkInterfaceType.Wman or
        NetworkInterfaceType.Wwanpp or
        NetworkInterfaceType.Wwanpp2;

    internal static bool HasNoPhysicalAddress(byte[]? physicalAddress) =>
        physicalAddress == null || physicalAddress.Length == 0 || physicalAddress.All(b => b == 0);

    internal static bool IsVirtualTunnelInterface(LocalInterfaceInfo nic)
    {
        // Linux IFF_TUN devices report operstate "unknown" (RFC 2863 IF_OPER_UNKNOWN -> OperationalStatus.Unknown).
        if (nic.Status is not (OperationalStatus.Up or OperationalStatus.Unknown)) return false;
        if (IsPhysicalOrNonTunnelType(nic.Type)) return false;
        return nic.Type is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp
            || HasNoPhysicalAddress(nic.PhysicalAddress);
    }

    internal static bool IsAdmittedTunFakeIp(
        IPAddress target,
        IPAddress? egressLocalAddress,
        IReadOnlyList<LocalInterfaceInfo> interfaces)
    {
        if (!AppPublicAddress.IsTunFakeIpCandidate(target)) return false;
        if (egressLocalAddress == null) return false;
        if (egressLocalAddress.AddressFamily != target.AddressFamily) return false;
        if (!AppPublicAddress.IsUsableTunnelSource(egressLocalAddress)) return false;
        if (AppPublicAddress.SameAddressBytes(target, egressLocalAddress)) return false;

        // Never allow targeting an IP owned by any local interface (e.g. a TUN adapter's own 198.18.0.1 IP).
        foreach (var nic in interfaces)
        {
            foreach (var local in nic.UnicastAddresses)
            {
                if (AppPublicAddress.SameAddressBytes(target, local)) return false;
            }
        }

        foreach (var nic in interfaces)
        {
            if (!IsVirtualTunnelInterface(nic)) continue;
            foreach (var local in nic.UnicastAddresses)
            {
                if (AppPublicAddress.SameAddressBytes(egressLocalAddress, local)) return true;
            }
        }
        return false;
    }
}
