using System.Net;
using Microsoft.AspNetCore.Http;

namespace Cordis.Console;

/// <summary>
/// Browser-trust fence for every console <c>/api</c> request. The console's API compiles and
/// runs arbitrary C# in this process (dynamic packages) and can replace the whole composition,
/// so it must not be drivable by a page the user merely visits. Two confused-deputy paths are
/// closed: DNS rebinding (Host names the attacker's domain while the socket lands here) and
/// cross-site requests fired from a malicious page. The Host fence binds every request —
/// a cross-origin <c>fetch</c> with a simple content type reaches the handler without a CORS
/// preflight, and its opaque response still leaves the side effect behind, so CORS is not a
/// defense here. Network reachability and authentication stay out of scope: this is not auth.
/// </summary>
internal static class ConsoleRequestTrust
{
    /// <summary>
    /// Decides whether one console API request may run: true when the Host is ours (loopback or
    /// explicitly trusted) and any attached browser markers are same-origin.
    /// </summary>
    /// <param name="host">The request's Host header value.</param>
    /// <param name="origin">The request's Origin header value, when present.</param>
    /// <param name="fetchSite">The request's Sec-Fetch-Site header value, when present.</param>
    /// <param name="trustedHosts">Non-loopback authorities this console serves, as bare <c>host</c> (any port) or <c>host:port</c>.</param>
    internal static bool IsTrusted(
        string? host,
        string? origin,
        string? fetchSite,
        IReadOnlyList<string> trustedHosts)
    {
        // Host fence (DNS-rebinding defense): the browser fills Host from the URL it believes it
        // is talking to, so a rebound page carries the attacker's domain even though the socket
        // reached this process. Host is the one header rebinding cannot forge.
        if (string.IsNullOrEmpty(host)
            || !Uri.TryCreate($"http://{host}", UriKind.Absolute, out var hostUrl))
        {
            return false;
        }

        if (!IsLoopbackHostname(hostUrl.Host) && !IsTrustedAuthority(hostUrl, trustedHosts))
        {
            return false;
        }

        // Cross-site fence: modern browsers label the initiator relationship on every fetch.
        if (string.Equals(fetchSite, "cross-site", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Origin fence: an attached Origin must be exactly this authority. Absent Origin is fine
        // — the Host fence already bound the request. The literal "null" (sandboxed iframe,
        // file: page) is an opaque origin and fails the parse below.
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out var originUrl)
            && string.Equals(originUrl.Host, hostUrl.Host, StringComparison.OrdinalIgnoreCase)
            && originUrl.Port == hostUrl.Port;
    }

    /// <summary>HttpContext overload reading the fence facts from request headers.</summary>
    internal static bool IsTrusted(HttpContext http, IReadOnlyList<string> trustedHosts)
        => IsTrusted(
            http.Request.Host.Value,
            http.Request.Headers.Origin,
            http.Request.Headers["Sec-Fetch-Site"],
            trustedHosts);

    /// <summary>
    /// Asserts one configured trusted-hosts entry is a bare authority (<c>host</c> or
    /// <c>host:port</c>). Anything a URL parse would silently rewrite is refused as a typo that
    /// must fail the mount loudly instead of broadening the grant.
    /// </summary>
    internal static void AssertTrustedAuthority(string entry)
    {
        if (Uri.TryCreate($"http://{entry}", UriKind.Absolute, out var parsed)
            && CanonicalAuthority(entry, parsed) == entry.ToLowerInvariant())
        {
            return;
        }

        throw new ArgumentException($"trustedHosts entry \"{entry}\" is not a bare host[:port] authority");
    }

    /// <summary>Whether a parsed hostname is a loopback name or address (localhost, 127.0.0.0/8, ::1).</summary>
    internal static bool IsLoopbackHostname(string hostname)
    {
        if (string.Equals(hostname, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Binding 0.0.0.0 serves every interface, but a LAN client reaches us through its own
        // address — not loopback, and trusted only when declared.
        return IPAddress.TryParse(hostname, out var address) && IPAddress.IsLoopback(address);
    }

    private static bool IsTrustedAuthority(Uri hostUrl, IReadOnlyList<string> trustedHosts)
    {
        foreach (var entry in trustedHosts)
        {
            if (!Uri.TryCreate($"http://{entry}", UriKind.Absolute, out var entryUrl))
            {
                continue;
            }

            if (!string.Equals(entryUrl.Host, hostUrl.Host, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Port-less entry matches any port; an entry that wrote a port must match it exactly.
            if (CanonicalAuthority(entry, entryUrl) == entryUrl.Host || entryUrl.Port == hostUrl.Port)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Canonical form of a parsed authority: <c>hostname</c> when no port was written, else
    /// <c>hostname:port</c>. The port is judged from URL parses under both schemes because their
    /// default ports differ, never from the raw string.
    /// </summary>
    private static string CanonicalAuthority(string entry, Uri entryUrl)
    {
        var port = entryUrl.Port > 0 && !entryUrl.IsDefaultPort
            ? entryUrl.Port
            : Uri.TryCreate($"https://{entry}", UriKind.Absolute, out var https) && !https.IsDefaultPort
                ? https.Port
                : -1;
        return port < 0 ? entryUrl.Host : $"{entryUrl.Host}:{port}";
    }
}
