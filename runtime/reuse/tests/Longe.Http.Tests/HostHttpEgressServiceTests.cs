using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Cordis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Longe.Http;
using Longe.Http.Host;

namespace Longe.Http.Tests;

public class HostHttpEgressServiceTests
{
    [Fact]
    public async Task Scope_disposal_does_not_close_a_shared_handler_used_by_another_scope()
    {
        await using var endpoint = await LoopbackEndpoint.StartAsync();
        await using var root = new Context();
        var factory = new HttpEgressClientFactory(HttpEgressPolicy.Capture(new DirectProxy()));
        var provider = root.Plugin(new HttpEgressServicePlugin(factory, ownsFactory: true));
        await provider.Completion;
        var firstScope = root.Fork();
        var secondScope = root.Fork();
        var first = firstScope.Require<IHttpEgressClientFactory>()
            .CreateClient(HttpEgressChannel.Llm, allowAutoRedirect: false);
        var second = secondScope.Require<IHttpEgressClientFactory>()
            .CreateClient(HttpEgressChannel.Llm, allowAutoRedirect: false);

        firstScope.OnDispose(() =>
        {
            first.Dispose();
            return default;
        });
        secondScope.OnDispose(() =>
        {
            second.Dispose();
            return default;
        });
        await firstScope.DisposeAsync();

        Assert.Equal("ok", await second.GetStringAsync(endpoint.Uri));

        await secondScope.DisposeAsync();
    }

    [Theory]
    [InlineData(HttpEgressChannel.Llm)]
    [InlineData(HttpEgressChannel.Usage)]
    [InlineData(HttpEgressChannel.PluginMarket)]
    [InlineData(HttpEgressChannel.Evm)]
    public async Task Credential_channels_never_replay_endpoint_cookies_between_requests_or_scopes(HttpEgressChannel channel)
    {
        await using var endpoint = await LoopbackEndpoint.StartAsync();
        using var factory = new HttpEgressClientFactory(HttpEgressPolicy.Capture(new DirectProxy()));
        using var first = factory.CreateClient(channel, allowAutoRedirect: false);
        using var second = factory.CreateClient(channel, allowAutoRedirect: false);

        Assert.Equal("ok", await first.GetStringAsync(endpoint.Uri));
        Assert.Equal("ok", await first.GetStringAsync(endpoint.Uri));
        Assert.Equal("ok", await second.GetStringAsync(endpoint.Uri));
    }

    /// <summary>
    /// #1099：换端口即跨源，下一跳只保留放行名单里的标准头——插件自定义的凭据头
    /// （<c>X-Agent-Key</c>）与非凭据自定义头都必须留在上一个源。
    /// </summary>
    [Fact]
    public async Task Scoped_client_redirect_drops_every_header_outside_the_allow_list_on_cross_port_hop()
    {
        var targetHeaders = new HeaderLog();
        await using var target = await EphemeralKestrel.StartAsync();
        target.Mount(routes => routes.MapGet("/next", context =>
        {
            targetHeaders.Add(context.Request.Headers);
            return context.Response.WriteAsync("ok");
        }));

        var sourceHeaders = new HeaderLog();
        await using var source = await EphemeralKestrel.StartAsync();
        source.Mount(routes => routes.MapGet("/start", context =>
        {
            sourceHeaders.Add(context.Request.Headers);
            context.Response.StatusCode = StatusCodes.Status302Found;
            context.Response.Headers.Location = target.Origin + "/next";
            return Task.CompletedTask;
        }));

        using var factory = new HttpEgressClientFactory(HttpEgressPolicy.Capture(new DirectProxy()));
        using var client = factory.CreateScopedClient(
            HttpEgressChannel.Plugin,
            uri => uri.Host is "127.0.0.1");
        using var request = new HttpRequestMessage(HttpMethod.Get, source.Origin + "/start");
        AddAllowListedHeaders(request);
        AddCredentialHeaders(request);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, sourceHeaders.Count);
        // 第一个源确实收到了凭据头，否则这条断言无法被证伪。
        Assert.Equal(SentinelAgentKey, sourceHeaders.Value("X-Agent-Key"));
        Assert.Equal(SentinelCustomToken, sourceHeaders.Value("X-Custom-Token"));

        Assert.Equal(1, targetHeaders.Count);
        Assert.Null(targetHeaders.Value("X-Agent-Key"));
        Assert.Null(targetHeaders.Value("X-Custom-Token"));
        Assert.Null(targetHeaders.Value("Authorization"));
        Assert.Null(targetHeaders.Value("Cookie"));
        Assert.Null(targetHeaders.Value("Proxy-Authorization"));
        Assert.Null(targetHeaders.Value("X-Api-Key"));

        foreach (var kept in new[]
                 {
                     "Accept", "Accept-Charset", "Accept-Encoding",
                     "Accept-Language", "User-Agent", "Cache-Control", "Pragma",
                 })
        {
            Assert.True(
                targetHeaders.Value(kept) is not null,
                $"allow-listed request header '{kept}' must survive a cross-origin hop");
        }
    }

    [Fact]
    public async Task Scoped_client_redirect_keeps_every_header_on_same_origin_hop()
    {
        var finalHeaders = new HeaderLog();
        await using var endpoint = await EphemeralKestrel.StartAsync();
        endpoint.Mount(routes =>
        {
            routes.MapGet("/start", context =>
            {
                context.Response.StatusCode = StatusCodes.Status302Found;
                context.Response.Headers.Location = "/next";
                return Task.CompletedTask;
            });
            routes.MapGet("/next", context =>
            {
                finalHeaders.Add(context.Request.Headers);
                return context.Response.WriteAsync("ok");
            });
        });

        using var factory = new HttpEgressClientFactory(HttpEgressPolicy.Capture(new DirectProxy()));
        using var client = factory.CreateScopedClient(
            HttpEgressChannel.Plugin,
            uri => uri.Host is "127.0.0.1");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.Origin + "/start");
        AddCredentialHeaders(request);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, finalHeaders.Count);
        Assert.Equal(SentinelAgentKey, finalHeaders.Value("X-Agent-Key"));
        Assert.Equal(SentinelCustomToken, finalHeaders.Value("X-Custom-Token"));
        Assert.Equal("Bearer a-secret", finalHeaders.Value("Authorization"));
    }

    [Fact]
    public async Task Scoped_client_redirect_to_ungranted_host_is_denied_before_the_second_hop()
    {
        var sourceHeaders = new HeaderLog();
        await using var source = await EphemeralKestrel.StartAsync();
        source.Mount(routes => routes.MapGet("/start", context =>
        {
            sourceHeaders.Add(context.Request.Headers);
            context.Response.StatusCode = StatusCodes.Status302Found;
            context.Response.Headers.Location = "http://denied.invalid/next";
            return Task.CompletedTask;
        }));

        using var factory = new HttpEgressClientFactory(HttpEgressPolicy.Capture(new DirectProxy()));
        using var client = factory.CreateScopedClient(
            HttpEgressChannel.Plugin,
            uri => uri.Host is "127.0.0.1");
        using var request = new HttpRequestMessage(HttpMethod.Get, source.Origin + "/start");
        AddCredentialHeaders(request);

        var denied = await Assert.ThrowsAsync<HttpEgressDeniedException>(
            () => client.SendAsync(request));

        Assert.Equal("denied.invalid", denied.Destination?.Host);
        Assert.Equal(1, sourceHeaders.Count);
    }

    /// <summary>
    /// https→http 降级无法在测试里用真实 TLS 端点观测（自签证书会被宿主默认校验拒绝，
    /// 而项目不允许给产品加信任开关），所以直接注入下一层 handler 观察第二跳。
    /// </summary>
    [Fact]
    public async Task Scoped_client_redirect_scheme_downgrade_drops_credential_headers()
    {
        var headers = new HeaderLog();
        using var client = new HttpClient(new HttpEgressClientFactory.ScopedEgressHandler(
            uri => uri.Host is "example.test",
            new SchemeDowngradeHandler(headers, "http://example.test/next")));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/start");
        AddAllowListedHeaders(request);
        AddCredentialHeaders(request);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, headers.Count);
        Assert.Equal(SentinelAgentKey, headers.Value("X-Agent-Key", hop: 0));
        Assert.Null(headers.Value("X-Agent-Key", hop: 1));
        Assert.Null(headers.Value("X-Custom-Token", hop: 1));
        Assert.Null(headers.Value("Authorization", hop: 1));
        Assert.Equal("application/json", headers.Value("Accept", hop: 1));
    }

    [Fact]
    public async Task Scoped_client_without_redirect_following_returns_the_3xx_and_never_sends_a_second_hop()
    {
        var targetHeaders = new HeaderLog();
        await using var target = await EphemeralKestrel.StartAsync();
        target.Mount(routes => routes.MapGet("/next", context =>
        {
            targetHeaders.Add(context.Request.Headers);
            return context.Response.WriteAsync("ok");
        }));

        var sourceHeaders = new HeaderLog();
        await using var source = await EphemeralKestrel.StartAsync();
        source.Mount(routes => routes.MapGet("/start", context =>
        {
            sourceHeaders.Add(context.Request.Headers);
            context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
            context.Response.Headers.Location = target.Origin + "/next";
            return Task.CompletedTask;
        }));

        using var factory = new HttpEgressClientFactory(HttpEgressPolicy.Capture(new DirectProxy()));
        using var client = factory.CreateScopedClient(
            HttpEgressChannel.Plugin,
            uri => uri.Host is "127.0.0.1",
            followRedirects: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, source.Origin + "/start");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal(1, sourceHeaders.Count);
        Assert.Equal(0, targetHeaders.Count);
    }

    [Fact]
    public async Task Scoped_client_without_redirect_following_still_denies_an_ungranted_first_hop()
    {
        await using var source = await EphemeralKestrel.StartAsync();
        source.Mount(routes => routes.MapGet("/start", context => context.Response.WriteAsync("ok")));

        using var factory = new HttpEgressClientFactory(HttpEgressPolicy.Capture(new DirectProxy()));
        using var client = factory.CreateScopedClient(
            HttpEgressChannel.Plugin,
            _ => false,
            followRedirects: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, source.Origin + "/start");

        await Assert.ThrowsAsync<HttpEgressDeniedException>(() => client.SendAsync(request));
    }

    private const string SentinelAgentKey = "csak_sentinel-agent-key";
    private const string SentinelCustomToken = "sentinel-custom-token";

    private static void AddCredentialHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer a-secret");
        request.Headers.TryAddWithoutValidation("Cookie", "session=a-secret");
        request.Headers.TryAddWithoutValidation("Proxy-Authorization", "Basic a-secret");
        request.Headers.TryAddWithoutValidation("X-Api-Key", "a-secret");
        request.Headers.TryAddWithoutValidation("X-Agent-Key", SentinelAgentKey);
        request.Headers.TryAddWithoutValidation("X-Custom-Token", SentinelCustomToken);
    }

    private static void AddAllowListedHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Accept-Charset", "utf-8");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN");
        request.Headers.TryAddWithoutValidation("User-Agent", "longe-egress-tests/1.0");
        request.Headers.TryAddWithoutValidation("Cache-Control", "no-store");
        request.Headers.TryAddWithoutValidation("Pragma", "no-cache");
    }

    /// <summary>逐跳请求头记录器；只存名字与值，用来断言某一跳是否带过某个头。</summary>
    private sealed class HeaderLog
    {
        private readonly ConcurrentQueue<IReadOnlyDictionary<string, string>> _entries = new();

        public int Count => _entries.Count;

        public void Add(IHeaderDictionary headers)
            => _entries.Enqueue(headers.ToDictionary(
                header => header.Key,
                header => header.Value.ToString(),
                StringComparer.OrdinalIgnoreCase));

        public void Add(IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
            => _entries.Enqueue(headers.ToDictionary(
                header => header.Key,
                header => string.Join(",", header.Value),
                StringComparer.OrdinalIgnoreCase));

        public string? Value(string name, int hop = 0)
        {
            var entries = _entries.ToArray();
            return hop < entries.Length && entries[hop].TryGetValue(name, out var value) ? value : null;
        }
    }

    /// <summary>先回一跳 302，再对第二跳回 200；用于替代真实 TLS 端点观测 scheme 降级。</summary>
    private sealed class SchemeDowngradeHandler(HeaderLog headers, string downgradeTo) : HttpMessageHandler
    {
        private int _calls;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            headers.Add(request.Headers);
            if (Interlocked.Increment(ref _calls) == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(downgradeTo);
                return Task.FromResult(redirect);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("ok"),
            });
        }
    }

    private sealed class DirectProxy : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri GetProxy(Uri destination) => destination;
        public bool IsBypassed(Uri host) => true;
    }

    private sealed class LoopbackEndpoint : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serve;

        private LoopbackEndpoint(TcpListener listener)
        {
            _listener = listener;
            Uri = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            _serve = ServeAsync();
        }

        public Uri Uri { get; }

        public static ValueTask<LoopbackEndpoint> StartAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ValueTask.FromResult(new LoopbackEndpoint(listener));
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                await _serve.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
            catch (SocketException) when (_stop.IsCancellationRequested)
            {
            }
            _stop.Dispose();
        }

        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                await using var stream = client.GetStream();
                var buffer = new byte[4096];
                using var request = new MemoryStream();
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, _stop.Token).ConfigureAwait(false);
                    request.Write(buffer, 0, read);
                    if (read == 0 || request.ToArray().AsSpan().IndexOf("\r\n\r\n"u8) >= 0)
                    {
                        break;
                    }
                }
                var hasCookie = System.Text.Encoding.ASCII.GetString(request.ToArray())
                    .Contains("\r\nCookie:", StringComparison.OrdinalIgnoreCase);
                var response = hasCookie
                    ? "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : "HTTP/1.1 200 OK\r\nSet-Cookie: session=secret; Path=/\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok";
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(response), _stop.Token)
                    .ConfigureAwait(false);
            }
        }
    }
}
