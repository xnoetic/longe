using System.Net;
using System.Net.Sockets;

namespace Longe.Agent.Tests;

// HttpListener cannot bind port 0. Serialize only the transfer from the probe to the
// listener and obtain a fresh endpoint if a different process took the port meanwhile.
internal static class LoopbackHttpFixture
{
    private static readonly object BindLock = new();

    internal static (HttpListener Listener, Uri Address) Start()
    {
        lock (BindLock)
        {
            for (var attempt = 0; ; attempt++)
            {
                using var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var address = new Uri($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/");
                var listener = new HttpListener();
                try
                {
                    listener.Prefixes.Add(address.AbsoluteUri);
                    probe.Stop();
                    listener.Start();
                    return (listener, address);
                }
                catch (HttpListenerException ex) when (attempt < 16 &&
                    (ex.NativeErrorCode is 48 or 98 or 10048 or 183 ||
                     ex.Message.Contains("in use", StringComparison.OrdinalIgnoreCase)))
                {
                    // EADDRINUSE on Darwin/Linux, WSAEADDRINUSE or duplicate prefix on Windows.
                    listener.Close();
                }
                catch
                {
                    listener.Close();
                    throw;
                }
            }
        }
    }
}
