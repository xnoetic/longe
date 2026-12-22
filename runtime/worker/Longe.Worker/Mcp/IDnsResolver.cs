using System.Net;
using System.Net.Sockets;

namespace Longe.Worker.Mcp;

// F-5, D-90 Q5 A, R-12, S-13, A-17.
// Injectable DNS resolver and IP-bound TCP socket connector so PersonalMcpGateway validates
// every resolved IP at actual connect time and opens TCP sockets directly to the validated IP
// (immune to DNS Rebinding) while allowing deterministic zero-container tests.

public interface IDnsResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct = default);
}

public sealed class SystemDnsResolver : IDnsResolver
{
    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host))
            return [];

        var trimmed = host.Trim().Trim('[', ']');
        if (IPAddress.TryParse(trimmed, out var literal))
            return [literal];

        return await Dns.GetHostAddressesAsync(trimmed, ct).ConfigureAwait(false);
    }
}

public interface ITcpSocketConnector
{
    Task<Stream> ConnectAsync(IPAddress validatedIp, int port, CancellationToken ct = default);
}

public sealed class SystemTcpSocketConnector : ITcpSocketConnector
{
    public async Task<Stream> ConnectAsync(IPAddress validatedIp, int port, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(validatedIp);
        var socket = new Socket(validatedIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(validatedIp, port), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
