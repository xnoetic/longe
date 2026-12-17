using System.Net;

namespace Longe.Http;

/// <summary>
/// Process-owned outbound client factory. Handler pools outlive composition
/// scopes; disposing one returned client never closes a pool still used by
/// another scope.
/// </summary>
public sealed class HttpEgressClientFactory : IHttpEgressClientFactory, IDisposable
{
    private static readonly Lazy<HttpEgressClientFactory> Shared = new(
        static () => new HttpEgressClientFactory(HttpEgressPolicy.CaptureDefault()),
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Gets the process-long fallback factory for direct library consumers.
    /// Published Hosts create and inject an earlier launch-time snapshot.
    /// </summary>
    public static IHttpEgressClientFactory SharedDefault => Shared.Value;

    private readonly HttpEgressPolicy _policy;
    private readonly WebFetchNetwork _webFetchNetwork;
    private readonly Dictionary<HttpEgressChannel, HttpMessageHandler> _redirecting = [];
    private readonly Dictionary<HttpEgressChannel, HttpMessageHandler> _nonRedirecting = [];
    private int _disposed;

    /// <summary>Creates the process-owned factory over one immutable policy snapshot.</summary>
    public HttpEgressClientFactory(HttpEgressPolicy policy) : this(policy, new WebFetchNetwork())
    {
    }

    internal HttpEgressClientFactory(HttpEgressPolicy policy, WebFetchNetwork network)
    {
        _webFetchNetwork = network;
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        foreach (var channel in Enum.GetValues<HttpEgressChannel>())
        {
            _redirecting.Add(channel, CreateHandler(channel, allowAutoRedirect: true));
            _nonRedirecting.Add(channel, CreateHandler(channel, allowAutoRedirect: false));
        }
    }

    /// <inheritdoc />
    public HttpChildEnvironmentPolicy ChildEnvironment => _policy.ChildEnvironment;

    /// <inheritdoc />
    public IDisposable RegisterSelfRoute(HttpEgressDirectRoute route)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _policy.RegisterSelfRoute(route);
    }

    /// <inheritdoc />
    public HttpClient CreateClient(HttpEgressChannel channel, bool allowAutoRedirect = true)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new HttpClient(
            allowAutoRedirect ? _redirecting[channel] : _nonRedirecting[channel],
            disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <inheritdoc />
    public HttpClient CreateScopedClient(HttpEgressChannel channel, Func<Uri, bool> allow)
        => CreateScopedClient(channel, allow, followRedirects: true);

    /// <inheritdoc />
    public HttpClient CreateScopedClient(
        HttpEgressChannel channel, Func<Uri, bool> allow, bool followRedirects)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(allow);
        return new HttpClient(
            new ScopedEgressHandler(allow, _nonRedirecting[channel], followRedirects),
            disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <inheritdoc />
    public HttpClient CreatePinnedClient(
        HttpEgressChannel channel,
        Func<Uri, bool>? allowLoopbackOrigin = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new HttpClient(
            new PinnedEgressHandler(_policy, _webFetchNetwork, channel, allowLoopbackOrigin),
            disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <inheritdoc />
    public HttpEgressRoute RouteFor(HttpEgressChannel channel, Uri destination)
        => _policy.RouteFor(channel, destination);

    /// <summary>Disposes the process-owned shared handler pools.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var handler in _redirecting.Values.Concat(_nonRedirecting.Values))
        {
            handler.Dispose();
        }
    }

    private HttpMessageHandler CreateHandler(HttpEgressChannel channel, bool allowAutoRedirect)
        => channel == HttpEgressChannel.WebFetch
            ? new WebFetchHandler(_policy, _webFetchNetwork)
            : new HttpClientHandler
            {
                AllowAutoRedirect = allowAutoRedirect,
                // 模型和用量账号的凭据只能来自本次请求，不能经共享池重放 cookie；市场下载无须 cookie；
                // 授权服务器 cookie 也不得在 token/discovery 请求之间复用。
                UseCookies = channel is not (HttpEgressChannel.Llm or HttpEgressChannel.Usage
                    or HttpEgressChannel.PluginMarket or HttpEgressChannel.Plugin or HttpEgressChannel.Evm
                    or HttpEgressChannel.McpOAuth),
                UseProxy = true,
                Proxy = new PolicyProxy(_policy, channel),
            };

    /// <summary>
    /// 能力门面门控 handler（v0.24 #462）：对请求目标与重定向链每一跳调用
    /// <paramref name="allow"/>；未放行目标抛 <see cref="HttpEgressDeniedException"/>。
    /// 包装池化非重定向 handler（经 <see cref="HttpMessageInvoker"/> 调用，永不释放它）。
    /// <para>
    /// <paramref name="followRedirects"/> 为 <see langword="true"/> 时手动跟随（≤8 跳；携带正文的
    /// 307/308 在有界缓冲内重放，超限直接返回 3xx）；为 <see langword="false"/> 时只发一跳，
    /// 3xx 原样返回调用方。无论哪种形态，**请求发出前**都已核过 <paramref name="allow"/>。
    /// </para>
    /// <para>
    /// 跨源跳转（#1099）只保留 <see cref="CrossOriginHeaderAllowList"/> 里的标准头，其余
    /// 请求头一律不复制——按拒绝名单剥离会让名单外的自定义凭据头（如 <c>X-Agent-Key</c>）
    /// 随同 host 换端口或 https→http 降级的跳转被带到另一个源。
    /// </para>
    /// </summary>
    internal sealed class ScopedEgressHandler(
        Func<Uri, bool> allow, HttpMessageHandler inner, bool followRedirects = true)
        : HttpMessageHandler
    {
        private const int MaxRedirectHops = 8;
        private const int MaxBufferedContentBytes = 4 * 1024 * 1024;
        private readonly HttpMessageInvoker _inner = new(inner, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var current = request;
            byte[]? bufferedContent = null;
            for (var hop = 0; ; hop++)
            {
                var uri = current.RequestUri
                    ?? throw new HttpEgressDeniedException(null, "request has no destination URI");
                if (!allow(uri))
                {
                    throw new HttpEgressDeniedException(
                        uri, $"destination '{uri.Scheme}://{uri.Authority}' is not granted to this plugin");
                }

                var response = await _inner.SendAsync(current, cancellationToken).ConfigureAwait(false);
                var location = response.Headers.Location;
                // 不跟随形态：首个请求照常过 allow，但 3xx 原样交回调用方，绝不发第二跳。
                if (!followRedirects
                    || location is null
                    || hop >= MaxRedirectHops
                    || !IsRedirect(response.StatusCode))
                {
                    return response;
                }

                var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (!allow(next))
                {
                    var denied = new HttpEgressDeniedException(
                        next,
                        $"redirect target '{next.Scheme}://{next.Authority}' is not granted to this plugin");
                    response.Dispose();
                    throw denied;
                }

                if (current.Content is not null && bufferedContent is null)
                {
                    var bytes = await ReadBoundedAsync(current.Content, cancellationToken)
                        .ConfigureAwait(false);
                    if (bytes is null)
                    {
                        // 正文超出重放缓冲：把 3xx 原样还给调用方，不静默丢弃。
                        return response;
                    }

                    bufferedContent = bytes;
                }

                var status = response.StatusCode;
                response.Dispose();
                current = CloneForRedirect(current, uri, next, status, bufferedContent);
            }
        }

        private static bool IsRedirect(System.Net.HttpStatusCode status)
            => status is System.Net.HttpStatusCode.MovedPermanently
                or System.Net.HttpStatusCode.Found
                or System.Net.HttpStatusCode.SeeOther
                or System.Net.HttpStatusCode.TemporaryRedirect
                or System.Net.HttpStatusCode.PermanentRedirect;

        private static async Task<byte[]?> ReadBoundedAsync(
            HttpContent content, CancellationToken cancellationToken)
        {
            using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return buffer.ToArray();
                }

                if (buffer.Length + read > MaxBufferedContentBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }
        }

        /// <summary>
        /// 跨源跳转时保留的请求头放行名单（#1099）：只保留明确无凭据语义的标准头，
        /// 其余请求头一律不复制。用放行名单而不是拒绝名单，是因为「凭据头」的集合无法
        /// 穷举——任何插件自定义的头都可能是凭据。
        /// </summary>
        internal static readonly HashSet<string> CrossOriginHeaderAllowList = new(
            StringComparer.OrdinalIgnoreCase)
        {
            "Accept",
            "Accept-Charset",
            "Accept-Encoding",
            "Accept-Language",
            "User-Agent",
            "Cache-Control",
            "Pragma",
        };

        private static bool IsSameOrigin(Uri a, Uri b)
            => string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
                && a.Port == b.Port;

        private static HttpRequestMessage CloneForRedirect(
            HttpRequestMessage original,
            Uri previous,
            Uri next,
            System.Net.HttpStatusCode status,
            byte[]? bufferedContent)
        {
            // 303 → GET；301/302 对 POST 按 HTTP 史惯例降为 GET；307/308 保留方法与正文。
            var dropBody = status == System.Net.HttpStatusCode.SeeOther
                || (status is System.Net.HttpStatusCode.MovedPermanently or System.Net.HttpStatusCode.Found
                    && original.Method == HttpMethod.Post);
            var follow = new HttpRequestMessage(
                dropBody ? HttpMethod.Get : original.Method, next);
            // 跨源（scheme/host/port 任一变化）只复制放行名单里的头（#1099）：allow
            // 谓词只授权 host 可达性，不授权任何请求头转发。
            var sameOrigin = IsSameOrigin(previous, next);
            foreach (var header in original.Headers)
            {
                if (string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase)
                    || !sameOrigin && !CrossOriginHeaderAllowList.Contains(header.Key))
                {
                    continue;
                }

                follow.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            if (!dropBody && bufferedContent is not null)
            {
                var copy = new ByteArrayContent(bufferedContent);
                foreach (var header in original.Content!.Headers)
                {
                    copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                follow.Content = copy;
            }

            if (original.Options.TryGetValue(
                    new HttpRequestOptionsKey<string?>("RequestId"), out var requestId))
            {
                follow.Options.Set(new HttpRequestOptionsKey<string?>("RequestId"), requestId);
            }

            return follow;
        }
    }

    private sealed class PolicyProxy(HttpEgressPolicy policy, HttpEgressChannel channel) : IWebProxy
    {
        public ICredentials? Credentials
        {
            get => policy.Proxy.Credentials;
            set => policy.Proxy.Credentials = value;
        }

        public Uri? GetProxy(Uri destination)
        {
            var route = policy.RouteFor(channel, destination);
            return route.Kind == HttpEgressRouteKind.Proxy
                ? policy.Proxy.GetProxy(destination)
                : destination;
        }

        public bool IsBypassed(Uri host)
            => policy.RouteFor(channel, host).Kind == HttpEgressRouteKind.Direct;
    }
}
