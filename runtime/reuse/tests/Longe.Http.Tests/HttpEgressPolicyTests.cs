using System.Net;
using System.Net.Sockets;
using Longe.Http;

namespace Longe.Http.Tests;

public class HttpEgressPolicyTests
{
    [Theory]
    [InlineData("http://localhost:1234/")]
    [InlineData("http://localhost.:1234/")]
    [InlineData("http://127.0.0.2:1234/")]
    [InlineData("http://[::1]:1234/")]
    [InlineData("http://[::ffff:127.0.0.9]:1234/")]
    public void Loopback_routes_bypass_the_delegate_proxy(string url)
    {
        var delegateProxy = new RecordingProxy(new Uri("http://proxy.invalid:8080"));
        var policy = HttpEgressPolicy.Capture(
            delegateProxy,
            selfRoutes: [],
            explicitDirectRoutes: []);

        var route = policy.RouteFor(HttpEgressChannel.Llm, new Uri(url));

        Assert.Equal(HttpEgressRouteKind.Direct, route.Kind);
        Assert.Equal(HttpEgressRouteReason.Loopback, route.Reason);
        Assert.False(delegateProxy.WasBypassQueried);
        Assert.False(delegateProxy.WasProxyQueried);
    }

    [Fact]
    public void Current_host_self_route_bypasses_the_delegate_proxy()
    {
        var delegateProxy = new RecordingProxy(new Uri("http://proxy.invalid:8080"));
        var policy = HttpEgressPolicy.Capture(
            delegateProxy,
            selfRoutes: [new HttpEgressDirectRoute("host.test", 8384)],
            explicitDirectRoutes: []);

        var route = policy.RouteFor(HttpEgressChannel.WebFetch, new Uri("http://HOST.test:8384/health"));

        Assert.Equal(HttpEgressRouteKind.Direct, route.Kind);
        Assert.Equal(HttpEgressRouteReason.SelfRoute, route.Reason);
        Assert.False(delegateProxy.WasBypassQueried);
    }

    [Fact]
    public void Dynamic_self_route_registration_is_exact_and_disposable()
    {
        var delegateProxy = new RecordingProxy(new Uri("http://proxy.invalid:8080"));
        using var factory = new HttpEgressClientFactory(HttpEgressPolicy.Capture(delegateProxy));
        var registration = factory.RegisterSelfRoute(new HttpEgressDirectRoute("0.0.0.0", 43123));

        var exact = factory.RouteFor(
            HttpEgressChannel.WebFetch,
            new Uri("http://0.0.0.0:43123/health"));
        var wrongPort = factory.RouteFor(
            HttpEgressChannel.WebFetch,
            new Uri("http://0.0.0.0:43124/health"));
        var unrelatedPrivate = factory.RouteFor(
            HttpEgressChannel.WebFetch,
            new Uri("http://192.168.1.9:43123/health"));

        Assert.Equal(HttpEgressRouteReason.SelfRoute, exact.Reason);
        Assert.Equal(HttpEgressRouteKind.Proxy, wrongPort.Kind);
        Assert.Equal(HttpEgressRouteKind.Proxy, unrelatedPrivate.Kind);

        registration.Dispose();
        Assert.Equal(
            HttpEgressRouteKind.Proxy,
            factory.RouteFor(
                HttpEgressChannel.WebFetch,
                new Uri("http://0.0.0.0:43123/health")).Kind);
    }

    [Fact]
    public void Explicit_direct_route_is_channel_scoped()
    {
        var delegateProxy = new RecordingProxy(new Uri("http://proxy.invalid:8080"));
        var policy = HttpEgressPolicy.Capture(
            delegateProxy,
            selfRoutes: [],
            explicitDirectRoutes:
            [
                new HttpEgressDirectRoute("telemetry.test", 4318, HttpEgressChannel.Telemetry),
            ]);

        var telemetry = policy.RouteFor(
            HttpEgressChannel.Telemetry,
            new Uri("http://telemetry.test:4318/v1/logs"));
        var llm = policy.RouteFor(
            HttpEgressChannel.Llm,
            new Uri("http://telemetry.test:4318/v1/logs"));

        Assert.Equal(HttpEgressRouteKind.Direct, telemetry.Kind);
        Assert.Equal(HttpEgressRouteReason.ExplicitDirect, telemetry.Reason);
        Assert.Equal(HttpEgressRouteKind.Proxy, llm.Kind);
        Assert.Equal(HttpEgressRouteReason.DelegateProxy, llm.Reason);
    }

    [Fact]
    public void Other_routes_delegate_to_the_captured_default_proxy()
    {
        var delegateProxy = new RecordingProxy(new Uri("http://proxy.invalid:8080"));
        var policy = HttpEgressPolicy.Capture(delegateProxy);

        var route = policy.RouteFor(HttpEgressChannel.WebSearch, new Uri("https://search.test/status"));

        Assert.Equal(HttpEgressRouteKind.Proxy, route.Kind);
        Assert.Equal(HttpEgressRouteReason.DelegateProxy, route.Reason);
        Assert.True(delegateProxy.WasBypassQueried);
        Assert.True(delegateProxy.WasProxyQueried);
    }

    [Fact]
    public void Captured_policy_keeps_the_launch_time_proxy_authority()
    {
        var captured = new RecordingProxy(new Uri("http://first.invalid:8080"));
        var replacement = new RecordingProxy(new Uri("http://second.invalid:8080"));
        var original = HttpClient.DefaultProxy;
        try
        {
            HttpClient.DefaultProxy = captured;
            var policy = HttpEgressPolicy.CaptureDefault();
            HttpClient.DefaultProxy = replacement;

            var route = policy.RouteFor(HttpEgressChannel.McpHttp, new Uri("https://mcp.test/server"));

            Assert.Equal(HttpEgressRouteKind.Proxy, route.Kind);
            Assert.True(captured.WasProxyQueried);
            Assert.False(replacement.WasProxyQueried);
        }
        finally
        {
            HttpClient.DefaultProxy = original;
        }
    }

    [Fact]
    public async Task Factory_uses_real_proxy_socket_and_loopback_bypass()
    {
        await using var origin = await LoopbackHttpEndpoint.StartAsync("origin");
        await using var proxy = await LoopbackHttpEndpoint.StartAsync("proxy");
        using var factory = new HttpEgressClientFactory(HttpEgressPolicy.Capture(
            new WebProxy(proxy.Uri),
            environment: new Dictionary<string, string>()));
        using var client = factory.CreateClient(HttpEgressChannel.Llm, allowAutoRedirect: false);

        var proxied = await client.GetStringAsync(new Uri("http://egress-probe.invalid/resource"));
        var direct = await client.GetStringAsync(origin.Uri);

        Assert.Equal("proxy", proxied);
        Assert.Equal("origin", direct);
        Assert.Equal(1, proxy.RequestCount);
        Assert.Equal(1, origin.RequestCount);
    }

    [Fact]
    public async Task Channel_specific_explicit_direct_route_controls_the_real_request_path()
    {
        await using var proxy = await LoopbackHttpEndpoint.StartAsync("proxy");
        using var factory = new HttpEgressClientFactory(HttpEgressPolicy.Capture(
            new WebProxy(proxy.Uri),
            explicitDirectRoutes:
            [
                new HttpEgressDirectRoute(
                    "channel-probe.invalid",
                    channel: HttpEgressChannel.Telemetry),
            ],
            environment: new Dictionary<string, string>()));
        using var telemetry = factory.CreateClient(
            HttpEgressChannel.Telemetry,
            allowAutoRedirect: false);
        using var llm = factory.CreateClient(
            HttpEgressChannel.Llm,
            allowAutoRedirect: false);

        _ = await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => telemetry.GetAsync("http://channel-probe.invalid/"));
        var proxied = await llm.GetStringAsync("http://channel-probe.invalid/");

        Assert.Equal("proxy", proxied);
        Assert.Equal(1, proxy.RequestCount);
    }

    [Fact]
    public void Model_authored_child_drops_only_credentialed_proxy_values()
    {
        const string sentinel = "sentinel-user:sentinel-password";
        var policy = HttpEgressPolicy.Capture(
            new RecordingProxy(new Uri("http://proxy.invalid:8080")),
            environment: new Dictionary<string, string>
            {
                ["HTTP_PROXY"] = $"http://{sentinel}@proxy.invalid:8080",
                ["https_proxy"] = "http://proxy.invalid:8080",
                ["NO_PROXY"] = "example.test",
            });

        var child = policy.ChildEnvironment.CreateOverlay(HttpChildTrustTier.ModelAuthoredWorker);

        Assert.Null(child["HTTP_PROXY"]);
        Assert.Equal("http://proxy.invalid:8080", child["https_proxy"]);
        Assert.Equal("example.test", child["NO_PROXY"]);
        Assert.DoesNotContain(sentinel, string.Join('|', policy.Diagnostics.Select(DiagnosticText)));
    }

    [Fact]
    public async Task Sentinel_proxy_credential_never_appears_in_failures_or_diagnostics()
    {
        const string sentinel = "proxy-sentinel-user:proxy-sentinel-password";
        var proxyUri = new Uri($"http://{sentinel}@127.0.0.1:1/");
        var policy = HttpEgressPolicy.Capture(
            new WebProxy(proxyUri),
            environment: new Dictionary<string, string>
            {
                ["HTTP_PROXY"] = proxyUri.AbsoluteUri,
            });
        using var factory = new HttpEgressClientFactory(policy);
        using var client = factory.CreateClient(
            HttpEgressChannel.WebSearch,
            allowAutoRedirect: false);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("http://credential-leak-probe.invalid/"));
        var diagnosticText = string.Join('|', policy.Diagnostics.Select(DiagnosticText));
        var captured = string.Join('|',
            failure.ToString(),
            failure.Message,
            diagnosticText,
            string.Join('|', policy.ChildEnvironment.Diagnostics.Select(DiagnosticText)));

        Assert.DoesNotContain(sentinel, captured, StringComparison.Ordinal);
        Assert.DoesNotContain("proxy-sentinel-password", captured, StringComparison.Ordinal);
        Assert.All(policy.Diagnostics, diagnostic =>
            Assert.Equal("HTTP_PROXY", diagnostic.VariableName));
    }

    [Fact]
    public void Trusted_and_interactive_children_follow_explicit_public_policy()
    {
        const string sentinel = "interactive-proxy-sentinel";
        var policy = HttpEgressPolicy.Capture(
            new RecordingProxy(new Uri("http://proxy.invalid:8080")),
            environment: new Dictionary<string, string>
            {
                ["HTTP_PROXY"] = $"http://{sentinel}:password@proxy.invalid:8080",
                ["http_proxy"] = "http://proxy.invalid:8080",
            },
            interactiveShellProxy: InteractiveShellProxyDisposition.Inherit);
        var cleanPolicy = HttpEgressPolicy.Capture(
            new RecordingProxy(new Uri("http://proxy.invalid:8080")),
            environment: new Dictionary<string, string>
            {
                ["HTTP_PROXY"] = $"http://{sentinel}:password@proxy.invalid:8080",
                ["http_proxy"] = "http://proxy.invalid:8080",
            },
            interactiveShellProxy: InteractiveShellProxyDisposition.Clean);

        var trusted = policy.ChildEnvironment.CreateOverlay(HttpChildTrustTier.TrustedHost);
        var interactive = policy.ChildEnvironment.CreateOverlay(HttpChildTrustTier.InteractiveShell);
        var clean = cleanPolicy.ChildEnvironment.CreateOverlay(HttpChildTrustTier.InteractiveShell);
        var diagnostics = string.Join('|', policy.Diagnostics.Select(DiagnosticText));

        Assert.Equal($"http://{sentinel}:password@proxy.invalid:8080", trusted["HTTP_PROXY"]);
        Assert.Null(interactive["HTTP_PROXY"]);
        Assert.Equal("http://proxy.invalid:8080", interactive["http_proxy"]);
        Assert.DoesNotContain(sentinel, diagnostics, StringComparison.Ordinal);
        Assert.All(HttpProxyEnvironment.Names, name => Assert.True(clean.ContainsKey(name)));
        Assert.All(clean.Values, Assert.Null);
    }

    [Fact]
    public void Replay_environment_is_deterministic_without_mutating_parent_input()
    {
        var parent = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HTTP_PROXY"] = "http://proxy.invalid:8080",
            ["Visible"] = "kept",
        };
        var policy = HttpEgressPolicy.Capture(
            new RecordingProxy(new Uri("http://proxy.invalid:8080")),
            environment: parent);

        var first = policy.ChildEnvironment.CreateEnvironment(
            parent,
            HttpChildTrustTier.ReplayOrTest);
        var second = policy.ChildEnvironment.CreateEnvironment(
            parent,
            HttpChildTrustTier.ReplayOrTest);

        Assert.Equal(first, second);
        Assert.DoesNotContain(first.Keys, HttpProxyEnvironment.IsProxyVariable);
        Assert.Equal("http://proxy.invalid:8080", parent["HTTP_PROXY"]);
    }

    [Fact]
    public void Windows_style_environment_names_are_merged_case_insensitively()
    {
        var policy = HttpEgressPolicy.Capture(
            new RecordingProxy(new Uri("http://proxy.invalid:8080")),
            environment: new Dictionary<string, string>
            {
                ["HTTP_PROXY"] = "http://upper.invalid:8080",
                ["http_proxy"] = "http://lower.invalid:8080",
            },
            environmentNamesCaseInsensitive: true);

        var child = policy.ChildEnvironment.CreateEnvironment(
            new Dictionary<string, string>
            {
                ["HTTP_PROXY"] = "ambient",
                ["Visible"] = "kept",
            },
            HttpChildTrustTier.TrustedHost,
            environmentNamesCaseInsensitive: true);

        Assert.Equal("http://lower.invalid:8080", child["http_proxy"]);
        Assert.Single(child.Keys, HttpProxyEnvironment.IsProxyVariable);
    }

    private static string DiagnosticText(HttpEgressDiagnostic diagnostic)
        => $"{diagnostic.VariableName}|{diagnostic.Channel}|{diagnostic.RouteKind}|{diagnostic.Reason}";

    private sealed class LoopbackHttpEndpoint : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serve;
        private readonly string _body;
        private int _requestCount;

        private LoopbackHttpEndpoint(TcpListener listener, string body)
        {
            _listener = listener;
            _body = body;
            Uri = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            _serve = ServeAsync();
        }

        public Uri Uri { get; }

        public int RequestCount => Volatile.Read(ref _requestCount);

        public static ValueTask<LoopbackHttpEndpoint> StartAsync(string body)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ValueTask.FromResult(new LoopbackHttpEndpoint(listener, body));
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
                Interlocked.Increment(ref _requestCount);
                await using var stream = client.GetStream();
                var buffer = new byte[4096];
                var received = 0;
                while (received < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(received), _stop.Token)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    received += read;
                    if (received >= 4
                        && buffer.AsSpan(0, received).IndexOf("\r\n\r\n"u8) >= 0)
                    {
                        break;
                    }
                }

                var body = System.Text.Encoding.UTF8.GetBytes(_body);
                var header = System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, _stop.Token).ConfigureAwait(false);
                await stream.WriteAsync(body, _stop.Token).ConfigureAwait(false);
            }
        }
    }

    private sealed class RecordingProxy(Uri proxy) : IWebProxy
    {
        public bool WasBypassQueried { get; private set; }

        public bool WasProxyQueried { get; private set; }

        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination)
        {
            WasProxyQueried = true;
            return proxy;
        }

        public bool IsBypassed(Uri host)
        {
            WasBypassQueried = true;
            return false;
        }
    }
}
