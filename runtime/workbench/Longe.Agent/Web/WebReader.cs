using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Longe.Agent;

// R-5, S-13 (#310). Reject special-use addresses before connecting and on every redirect.
internal static class WebTarget
{
    internal static bool TryParse(string value, bool service, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (value.Length is 0 or > 4096 || value.Any(char.IsWhiteSpace) || value.Any(char.IsControl) || value.Contains('\\') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var parsed) || parsed.Port <= 0 || parsed.IsLoopback ||
            parsed.Scheme is not ("http" or "https") || parsed.UserInfo.Length > 0 ||
            service && (parsed.Scheme != "https" || parsed.Query.Length != 0 || parsed.Fragment.Length != 0)) return false;
        string host;
        try { host = parsed.IdnHost.TrimEnd('.'); }
        catch (UriFormatException) { return false; }
        if (IPAddress.TryParse(host, out var address))
        {
            if (!Public(address)) return false;
        }
        else if (parsed.HostNameType != UriHostNameType.Dns || !host.Contains('.') ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)) return false;
        uri = parsed;
        return true;
    }

    internal static bool Public(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return b[0] is not (0 or 10 or 127 or >= 224) && (b[0], b[1], b[2]) is not
                ((100, >= 64 and <= 127, _) or (169, 254, _) or (172, >= 16 and <= 31, _) or
                 (192, 0, 0 or 2) or (192, 88, 99) or (192, 168, _) or (198, 18 or 19, _) or
                 (198, 51, 100) or (203, 0, 113));
        // Only global unicast 2000::/3. Exclude special-purpose, documentation and tunnel ranges.
        return address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 &&
            (b[0] & 0xe0) == 0x20 && (b[0], b[1], b[2], b[3]) is not
                ((0x20, 0x01, <= 1, _) or (0x20, 0x01, 0x0d, 0xb8) or (0x20, 0x02, _, _) or (0x3f, 0xff, <= 0xf, _));
    }
}

internal sealed class WebFailure(string code, string reason) : Exception(reason)
{
    internal string Code { get; } = code;
    internal static WebFailure Blocked() => new("WEB_ADDRESS", "只允许访问公开的 HTTP 或 HTTPS 网页。");
    internal static WebFailure TooLarge() => new("WEB_LIMIT", "响应正文超过 512 KiB，已停止读取。");
    internal static WebFailure Unreadable() => new("WEB_FORMAT", "无法安全提取文字，已省略内容。");
}

internal sealed record WebContent(string Source, string Text);

// All real requests run through the same URL, DNS and size checks. Tests replace only DNS and the final transport.
internal sealed class WebReader(Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null,
    Func<HttpRequestMessage, IPAddress, CancellationToken, Task<HttpResponseMessage>>? send = null,
    TimeSpan? timeout = null)
{
    internal const int MaxBytes = 512 * 1024;
    private const int Redirects = 4;

    internal async Task<WebContent> ReadAsync(WebRequestData input, Uri endpoint, Func<string> credential,
        Action check, CancellationToken stop)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
        budget.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));
        var token = budget.Token;
        try
        {
            var search = input.Tool == WebTools.Search;
            // A failed unlock must not disclose even the search host to DNS. Page requests never
            // obtain the key bytes. The host checks their non-interactive presence at the same boundary.
            check();
            var secret = search ? credential() : null;
            var target = search ? endpoint.AbsoluteUri + "?q=" + Uri.EscapeDataString(input.Value) : input.Value;
            for (int hop = 0; ; hop++)
            {
                check();
                token.ThrowIfCancellationRequested();
                if (!WebTarget.TryParse(target, false, out var uri)) throw WebFailure.Blocked();
                var host = uri.IdnHost;
                var addresses = IPAddress.TryParse(host, out var literal) ? [literal] :
                    await (resolver ?? Dns.GetHostAddressesAsync)(host, token).WaitAsync(token).ConfigureAwait(false);
                if (addresses.Length == 0 || !addresses.All(WebTarget.Public)) throw WebFailure.Blocked();
                using var request = new HttpRequestMessage(HttpMethod.Get, uri) { VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                request.Headers.Accept.ParseAdd(search ? "application/json" : "text/html, text/plain, application/xhtml+xml");
                check();
                if (secret != null) request.Headers.Add("X-Subscription-Token", secret);
                token.ThrowIfCancellationRequested();
                check();
                using var handler = PinnedHandler(addresses[0], uri.Port, check);
                using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                using var response = await (send != null ? send(request, addresses[0], token) :
                    http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)).WaitAsync(token).ConfigureAwait(false);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    // Never follow a search redirect: its credential is bound to the configured service only.
                    if (search || hop >= Redirects || response.Headers.Location is not { } location ||
                        !Uri.TryCreate(uri, location, out var next) || uri.Scheme == "https" && next.Scheme != "https")
                        throw new WebFailure("WEB_REDIRECT", "未跟随不受支持的重定向。");
                    target = next.AbsoluteUri;
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new WebFailure("WEB_STATUS", $"服务返回 HTTP {(int)response.StatusCode}。");
                var headers = response.Content.Headers;
                if (headers.ContentLength > MaxBytes) throw WebFailure.TooLarge();
                var type = headers.ContentType?.MediaType?.ToLowerInvariant();
                if (headers.ContentEncoding.Count != 0 || headers.ContentDisposition?.DispositionType.Equals("attachment", StringComparison.OrdinalIgnoreCase) == true ||
                    (search ? type != "application/json" : type is not ("text/html" or "text/plain" or "application/xhtml+xml")))
                    throw WebFailure.Unreadable();
                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var buffer = new byte[MaxBytes + 1];
                var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
                if (length > MaxBytes) throw WebFailure.TooLarge();
                var body = Wire.Utf8.GetString(buffer, 0, length);
                if (secret != null && body.Contains(secret, StringComparison.Ordinal)) throw WebFailure.Unreadable();
                var text = search ? WebText.SearchResults(body, token) : WebText.Extract(body, type == "text/plain", token);
                if (secret != null && text.Contains(secret, StringComparison.Ordinal)) throw WebFailure.Unreadable();
                token.ThrowIfCancellationRequested();
                check();
                return new(search ? endpoint.AbsoluteUri : uri.AbsoluteUri, text);
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        { throw new WebFailure("WEB_TIMEOUT", "请求超时，已停止读取。"); }
        catch (Exception e) when (e is HttpRequestException or IOException or SocketException)
        { throw new WebFailure("WEB_NETWORK", "无法连接到目标网站。"); }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException or InvalidOperationException)
        { throw WebFailure.Unreadable(); }
    }

    // Pin the connected endpoint, keeping the original URI for TLS/SNI and certificate validation. No second lookup.
    internal static SocketsHttpHandler PinnedHandler(IPAddress ip, int port, Action check) => new()
    {
        // D-112 / S-13. Do not propagate Host activity baggage, traceparent or correlation headers.
        ActivityHeadersPropagator = null,
        UseCookies = false, UseProxy = false, AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None, MaxResponseHeadersLength = 32, MaxResponseDrainSize = 0,
        ConnectCallback = async (_, token) =>
        {
            check();
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(ip, port), token).ConfigureAwait(false);
                check();
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        }
    };
}
