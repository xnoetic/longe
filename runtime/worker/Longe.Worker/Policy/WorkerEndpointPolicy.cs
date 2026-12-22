using System.Net;
using System.Net.Sockets;
using Longe.Worker.Mcp;

namespace Longe.Worker.Policy;

/// <summary>
/// R-8: Shared rule for endpoints named by an administrator or the deployment (enterprise MCP, model providers, BYOK
/// templates, token exchange). They receive credentials, so plaintext http is limited to loopback, and link-local or
/// cloud metadata addresses are refused both as written and as resolved when connecting. Employee-supplied servers follow
/// the stricter <see cref="PersonalMcpIpPolicy"/>.
/// </summary>
public static class WorkerEndpointPolicy
{
    private static readonly HashSet<string> MetadataHostnames = new(StringComparer.OrdinalIgnoreCase)
    {
        "metadata.google.internal",
        "metadata.goog"
    };

    private static readonly CidrRange[] ForbiddenRanges =
    [
        PersonalMcpIpPolicy.MustParse("169.254.0.0/16"),      // Link-local, including 169.254.169.254
        PersonalMcpIpPolicy.MustParse("fe80::/10"),           // Link-local
        PersonalMcpIpPolicy.MustParse("fd00:ec2::254/128"),   // Cloud metadata outside the link-local range
        PersonalMcpIpPolicy.MustParse("100.100.100.200/32"),
        PersonalMcpIpPolicy.MustParse("192.0.0.192/32"),
        PersonalMcpIpPolicy.MustParse("168.63.129.16/32"),
        PersonalMcpIpPolicy.MustParse("0.0.0.0/8"),           // Unspecified: some systems route it to the local host
        PersonalMcpIpPolicy.MustParse("::/128")
    ];

    /// <summary>Returns the parsed endpoint, or null and a reason that is safe to show.</summary>
    public static Uri? Validate(string? url, out string reason)
    {
        reason = string.Empty;
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.UserInfo.Length > 0)
        {
            reason = "端点必须为合法的 http/https 地址，且不含用户信息。";
            return null;
        }

        if (MetadataHostnames.Contains(PersonalMcpIpPolicy.NormalizeHost(uri.IdnHost)) ||
            (IPAddress.TryParse(uri.IdnHost, out var ip) && IsForbiddenAddress(ip)))
        {
            reason = "端点不可为链路本地或云元数据地址。";
            return null;
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            reason = "除回环地址外，端点必须使用 https。";
            return null;
        }

        return uri;
    }

    public static bool IsForbiddenAddress(IPAddress ip) => ForbiddenRanges.Any(r => PersonalMcpIpPolicy.Contains(r, ip));

    /// <summary>
    /// R-8: Never follows a 3xx and re-checks the resolved address on every connection, so a name that starts to
    /// resolve to a metadata address is refused too. Keeps no cookies: the clients built on it serve many employees, and
    /// one employee's login cookie must not travel with another's request. Behind an egress proxy the check applies to the proxy's address.
    /// </summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = ConnectAsync
    };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
        if (addresses.Length == 0 || addresses.Any(IsForbiddenAddress))
            throw new HttpRequestException("Endpoint address refused by policy.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
