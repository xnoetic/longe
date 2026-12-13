using System.Net;
using Cordis.Loader;

namespace Cordis.Console.Tests;

/// <summary>
/// 浏览器信任闸：控制台 /api 能编译执行任意 C#，必须挡住用户顺手打开的某个网页
/// 驱动它——跨源简单请求不触发 CORS 预检，副作用照样落地，所以 CORS 不是防线。
/// </summary>
public class ConsoleRequestTrustTests
{
    [Theory]
    // 回环 Host、无浏览器标记：终端里 curl 与本机面板自身。
    [InlineData("127.0.0.1:8080", null, null, true)]
    [InlineData("localhost:8080", null, null, true)]
    [InlineData("[::1]:8080", null, null, true)]
    // 同源浏览器请求：Origin 与 Host 一致。
    [InlineData("127.0.0.1:8080", "http://127.0.0.1:8080", "same-origin", true)]
    // DNS rebinding：套接字落到本进程，但 Host 是攻击者的域名。
    [InlineData("evil.example:8080", null, null, false)]
    // 跨站发起：显式 cross-site 标记直接拒。
    [InlineData("127.0.0.1:8080", "https://evil.example", "cross-site", false)]
    // 没有 Sec-Fetch-Site 的老浏览器：Origin 闸仍然把跨源挡住。
    [InlineData("127.0.0.1:8080", "https://evil.example", null, false)]
    // 端口不同即跨源。
    [InlineData("127.0.0.1:8080", "http://127.0.0.1:9090", null, false)]
    // 不透明 origin（sandbox iframe / file: 页面）。
    [InlineData("127.0.0.1:8080", "null", null, false)]
    // 缺失 Host 无法判定归属。
    [InlineData(null, null, null, false)]
    public void Fences_untrusted_browser_requests(string? host, string? origin, string? fetchSite, bool expected)
        => Assert.Equal(expected, ConsoleRequestTrust.IsTrusted(host, origin, fetchSite, []));

    [Theory]
    // 声明了 host:port 的 LAN 授权：精确匹配才放行。
    [InlineData("box.lan:8080", "box.lan:8080", true)]
    [InlineData("box.lan:9090", "box.lan:8080", false)]
    // 不带端口的授权对任意端口生效。
    [InlineData("box.lan:9090", "box.lan", true)]
    [InlineData("other.lan:8080", "box.lan", false)]
    public void Honors_declared_trusted_hosts(string host, string trusted, bool expected)
        => Assert.Equal(expected, ConsoleRequestTrust.IsTrusted(host, null, null, [trusted]));

    [Theory]
    [InlineData("http://box.lan")]
    [InlineData("box.lan/api")]
    [InlineData("box.lan:")]
    public void Rejects_non_authority_trusted_entries(string entry)
        => Assert.Throws<ArgumentException>(() => ConsoleRequestTrust.AssertTrustedAuthority(entry));

    [Fact]
    public async Task Live_console_refuses_cross_site_package_define()
    {
        var catalog = new PluginCatalog();
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        var context = new Context();
        var loader = new CompositionLoader(catalog, _ => null);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - id: console
                name: console
                config:
                  host: "127.0.0.1"
                  port: 0
            """);
        management.Attach(mounted);
        await context.StartAsync();

        try
        {
            var url = context.Require<IConsoleEndpoint>().Url;
            using var http = new HttpClient();

            // 恶意页面能发出的最强形态：简单 content-type 绕过预检，副作用本可落地。
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/packages/define")
            {
                Content = new StringContent(
                    """{"pluginId":"pwn","source":"class X {}"}""",
                    System.Text.Encoding.UTF8,
                    "text/plain"),
            };
            request.Headers.Add("Origin", "https://evil.example");
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

            // 闸挡住的是副作用，不只是响应：包没有被定义。
            using var state = await http.GetAsync($"{url}/api/state");
            Assert.DoesNotContain("pwn", await state.Content.ReadAsStringAsync());
        }
        finally
        {
            await context.DisposeAsync();
        }
    }
}
