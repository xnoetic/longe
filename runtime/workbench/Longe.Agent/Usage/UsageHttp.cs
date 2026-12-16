using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Longe.Agent;

// D-43 / R-33. Ported from longe-legacy 7d9f6a6 (src/Longe.Usage.Providers/UsageHttp.cs).
// Strict read-only HTTP client: no auto-redirects, no shared cookies, no proxy, 2 MiB body cap.
internal static class UsageHttp
{
    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        MaxResponseHeadersLength = 64,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    internal static HttpRequestMessage Request(string url, string secret, string? body = null, bool cookie = false)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Any(char.IsControl))
            throw new UsageException("bad-input", "凭据为空或格式不正确。");
        var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (cookie) request.Headers.Add("Cookie", secret);
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Headers.Accept.Add(new("application/json"));
        request.Headers.UserAgent.ParseAdd("Longe-Usage/1.0");
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    internal static async ValueTask<JsonDocument> ReadAsync(HttpClient http, HttpRequestMessage request, CancellationToken cancellation)
    {
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            // 请求 handler 必须禁止自动重定向；再验证最终 URI，防止错误配置的测试/宿主泄漏读数。
            if (response.RequestMessage?.RequestUri is { } final && final != request.RequestUri) throw UsageJson.Protocol();
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new UsageException("auth", "凭据无效、已失效或没有查询权限，请更新凭据并确认账号权限。");
            if ((int)response.StatusCode == 429)
            {
                var delay = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromMinutes(5);
                throw new UsageException("rate-limited", "平台暂时限流，请稍后重试。", TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, 3600)));
            }
            if ((int)response.StatusCode >= 500) throw new UsageException("network", "平台服务暂时不可用。");
            if (!response.IsSuccessStatusCode) throw UsageJson.Protocol();
            const int maximum = 2 * 1024 * 1024;
            if (response.Content.Headers.ContentLength > maximum) throw UsageJson.Protocol();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384];
            while (true)
            {
                int length = await stream.ReadAsync(chunk, cancellation).ConfigureAwait(false);
                if (length == 0) break;
                if (buffer.Length + length > maximum) throw UsageJson.Protocol();
                buffer.Write(chunk, 0, length);
            }
            var document = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), new() { MaxDepth = 48 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) { document.Dispose(); throw UsageJson.Protocol(); }
            return document;
        }
        catch (JsonException) { throw UsageJson.Protocol(); }
        catch (HttpRequestException) { throw new UsageException("network", "无法连接平台，请稍后重试。"); }
        catch (IOException) { throw new UsageException("network", "平台连接中断，请稍后重试。"); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new UsageException("network", "平台查询超时，请稍后重试。"); }
    }
}
