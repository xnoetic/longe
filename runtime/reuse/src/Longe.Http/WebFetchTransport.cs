using System.Net;
using System.Net.Sockets;

namespace Longe.Http;

/// <summary>模型 fetch 的无敏感信息 transport 拒绝；不携带原始异常或 URL。</summary>
public sealed class WebFetchTransportException : Exception
{
    internal WebFetchTransportException(string code, Exception? transportCause = null) : base(code)
    {
        Code = code;
        TransportCause = transportCause;
    }

    /// <summary>供 Web domain 映射的稳定错误码。</summary>
    public string Code { get; }

    /// <summary>
    /// 供受控分类器读取的底层 transport 原因（不挂入 <see cref="Exception.InnerException"/>，
    /// 保证 <see cref="Exception.ToString"/> 不泄漏原始异常文本或 URL）。
    /// </summary>
    public Exception? TransportCause { get; }
}

// 系统 DNS/socket 边界；测试只替换 I/O，不可替换准入分类器。
internal class WebFetchNetwork
{
    internal virtual async ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellation)
        => await Dns.GetHostAddressesAsync(host, cancellation).ConfigureAwait(false);

    internal virtual async ValueTask<WebFetchConnection> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellation)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endpoint, cancellation).ConfigureAwait(false);
            var peer = socket.RemoteEndPoint as IPEndPoint
                ?? throw new WebFetchTransportException("WEB_DESTINATION_REFUSED");
            return new(new NetworkStream(socket, ownsSocket: true), peer);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

internal sealed record WebFetchConnection(Stream Stream, IPEndPoint Peer);

internal sealed class WebFetchHandler(HttpEgressPolicy policy, WebFetchNetwork network) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get)
        {
            throw new WebFetchTransportException("WEB_BAD_URL");
        }

        // 不继承 caller 的 Host、cookie、authorization、body 或其他 ambient headers。
        return PinnedEgressTransport.SendAsync(
            policy,
            network,
            HttpEgressChannel.WebFetch,
            request,
            allowLoopbackOrigin: null,
            forwardHeadersAndContent: false,
            cancellationToken);
    }
}

/// <summary>
/// 通用单跳 DNS/IP 固定出站 handler：供插件/传感器使用。与 <see cref="WebFetchHandler"/> 共享
/// Direct 路由门控、DNS 解答固定与 socket Peer 校验，但保留调用方显式指定的 HTTP 方法、
/// 请求体及非 hop-by-hop / 非 Host 请求头。
/// </summary>
internal sealed class PinnedEgressHandler(
    HttpEgressPolicy policy,
    WebFetchNetwork network,
    HttpEgressChannel channel,
    Func<Uri, bool>? allowLoopbackOrigin = null) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => PinnedEgressTransport.SendAsync(
            policy,
            network,
            channel,
            request,
            allowLoopbackOrigin,
            forwardHeadersAndContent: true,
            cancellationToken);
}

internal static class PinnedEgressTransport
{
    private static readonly HashSet<string> HopByHopAndHostHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host",
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "Proxy-Connection",
        "TE",
        "Trailer",
        "Transfer-Encoding",
        "Upgrade",
    };

    internal static async Task<HttpResponseMessage> SendAsync(
        HttpEgressPolicy policy,
        WebFetchNetwork network,
        HttpEgressChannel channel,
        HttpRequestMessage request,
        Func<Uri, bool>? allowLoopbackOrigin,
        bool forwardHeadersAndContent,
        CancellationToken cancellationToken)
    {
        var uri = request.RequestUri;
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https")
            || uri.AbsoluteUri.Length > 8192 || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new WebFetchTransportException("WEB_BAD_URL");
        }

        cancellationToken.ThrowIfCancellationRequested();
        HttpEgressRoute route;
        try
        {
            // 线性化点：本 hop 只问一次 Boot authority；下游不再访问 proxy/matcher。
            route = policy.RouteFor(channel, uri);
        }
        catch
        {
            throw new WebFetchTransportException("WEB_ROUTE_REFUSED");
        }

        if (route.Kind != HttpEgressRouteKind.Direct)
        {
            // 本地 DNS 不能证明 proxy-side DNS 安全；绝不联系 proxy 或偷偷改直连。
            throw new WebFetchTransportException("WEB_ROUTE_REFUSED");
        }

        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(uri.IdnHost, out var literal)
                ? [literal]
                : await network.ResolveAsync(uri.IdnHost, cancellationToken).ConfigureAwait(false);
            // 拷贝 exact answer set，避免 resolver 返回的可变数组在 admission 后变化。
            addresses = addresses.Select(address => address.AddressFamily == AddressFamily.InterNetworkV6
                ? new IPAddress(address.GetAddressBytes(), address.ScopeId)
                : new IPAddress(address.GetAddressBytes())).ToArray();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception dnsError) { throw new WebFetchTransportException("WEB_FETCH_DNS_FAILED", dnsError); }

        if (!IsAdmittedDestination(uri, addresses, allowLoopbackOrigin))
        {
            throw new WebFetchTransportException("WEB_DESTINATION_REFUSED");
        }

        // Direct 已由 authority 选定；每 hop 独立池，不能复用上次 DNS/peer 或跨 origin 池。
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            Credentials = null,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            // 每 hop 不复用连接；禁止 response Dispose 启动超出 fetch/scope 的后台 drain。
            MaxResponseDrainSize = 0,
            ResponseDrainTimeout = TimeSpan.Zero,
            ConnectCallback = async (context, token) =>
            {
                if (!string.Equals(context.DnsEndPoint.Host, uri.IdnHost, StringComparison.OrdinalIgnoreCase)
                    || context.DnsEndPoint.Port != uri.Port)
                {
                    throw new WebFetchTransportException("WEB_DESTINATION_REFUSED");
                }

                var connectErrors = new List<Exception>();
                foreach (var address in addresses.Distinct())
                {
                    WebFetchConnection connection;
                    try
                    {
                        connection = await network.ConnectAsync(new IPEndPoint(address, uri.Port), token).ConfigureAwait(false);
                    }
                    catch (SocketException socketError)
                    {
                        connectErrors.Add(socketError);
                        continue;
                    }
                    // actual native peer 必须匹配本次请求的 pinned endpoint；不接受第二次 hostname lookup。
                    if (!connection.Peer.Address.Equals(address) || connection.Peer.Port != uri.Port)
                    {
                        await connection.Stream.DisposeAsync().ConfigureAwait(false);
                        throw new WebFetchTransportException("WEB_DESTINATION_REFUSED");
                    }
                    return connection.Stream;
                }
                throw new WebFetchTransportException(
                    "WEB_NETWORK",
                    connectErrors.Count switch
                    {
                        0 => null,
                        1 => connectErrors[0],
                        _ => new AggregateException(connectErrors),
                    });
            },
        };
        var invoker = new HttpMessageInvoker(handler, disposeHandler: true);
        // 原始 hostname 留在 URI，BCL 执行默认 TLS SNI/hostname/certificate validation。
        var outbound = new HttpRequestMessage(request.Method, uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        try
        {
            if (forwardHeadersAndContent)
            {
                outbound.Content = request.Content;
                CopySafeHeaders(request, outbound);
            }

            var response = await invoker.SendAsync(outbound, cancellationToken).ConfigureAwait(false);
            response.Content = new TransportOwnedContent(
                response.Content ?? new ByteArrayContent([]),
                invoker);
            return response;
        }
        catch (OperationCanceledException) { invoker.Dispose(); throw; }
        catch (Exception error)
        {
            invoker.Dispose();
            for (Exception? current = error; current is not null; current = current.InnerException)
            {
                if (current is WebFetchTransportException refusal)
                {
                    throw refusal;
                }
            }
            throw new WebFetchTransportException("WEB_NETWORK", error);
        }
        finally
        {
            // 调用方拥有 request.Content 的生命周期，不能随 outbound 释放。
            outbound.Content = null;
            outbound.Dispose();
        }
    }

    private static bool IsAdmittedDestination(
        Uri uri,
        IPAddress[] addresses,
        Func<Uri, bool>? allowLoopbackOrigin)
    {
        if (addresses.Length == 0)
        {
            return false;
        }

        if (addresses.All(PublicAddress.IsPublic))
        {
            return true;
        }

        return allowLoopbackOrigin is not null
            && addresses.All(IsPureLoopback)
            && allowLoopbackOrigin(uri);
    }

    private static bool IsPureLoopback(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.ScopeId != 0)
            {
                return false;
            }

            return address.IsIPv4MappedToIPv6
                ? IPAddress.IsLoopback(address.MapToIPv4())
                : IPAddress.IsLoopback(address);
        }

        return address.AddressFamily == AddressFamily.InterNetwork && IPAddress.IsLoopback(address);
    }

    private static void CopySafeHeaders(HttpRequestMessage source, HttpRequestMessage destination)
    {
        HashSet<string>? dynamicHopByHop = null;
        if (source.Headers.Connection.Count > 0)
        {
            dynamicHopByHop = new HashSet<string>(source.Headers.Connection, StringComparer.OrdinalIgnoreCase);
        }

        foreach (var header in source.Headers)
        {
            if (HopByHopAndHostHeaders.Contains(header.Key)
                || (dynamicHopByHop is not null && dynamicHopByHop.Contains(header.Key)))
            {
                continue;
            }

            destination.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
    }
}

// ResponseHeadersRead 后，池必须活到 bounded body reader 完成/取消并 dispose response。
internal sealed class TransportOwnedContent : HttpContent
{
    private readonly HttpContent _content;
    private readonly HttpMessageInvoker _owner;

    internal TransportOwnedContent(HttpContent content, HttpMessageInvoker owner)
    {
        _content = content;
        _owner = owner;
        foreach (var header in content.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => _content.CopyToAsync(stream);
    protected override bool TryComputeLength(out long length) { length = 0; return false; }
    protected override Task<Stream> CreateContentReadStreamAsync()
        => _content.ReadAsStreamAsync();
    protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        => _content.ReadAsStreamAsync(cancellationToken);
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _content.Dispose(); _owner.Dispose(); }
        base.Dispose(disposing);
    }
}

internal static class PublicAddress
{
    // 保守拒绝 special-purpose/reserved；不把 operator bypass 当作 permission。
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
