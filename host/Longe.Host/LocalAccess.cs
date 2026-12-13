using Longe.Core;
using System.Security.Cryptography;
using System.Text;

namespace Longe.Host;

// Debug owner and short-lived UI sessions share the same subject, never the same bearer credential.
// In-memory tickets work once. Closing this process revokes all tickets and sessions.
internal sealed class LocalAccess
{
    private readonly byte[] owner;
    private readonly TimeProvider clock;
    private readonly Lock sync = new();
    private readonly Dictionary<string, DateTimeOffset> tickets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> sessions = new(StringComparer.Ordinal);

    public string Instance { get; } = Guid.NewGuid().ToString("N");

    public LocalAccess(string home, TimeProvider time)
    {
        clock = time;
        owner = DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64);
        if (!IsSecret(Encoding.ASCII.GetString(owner))) throw new IOException("Invalid owner key.");
    }

    private static bool IsSecret(string? s) =>
        s is { Length: 64 } && s.All(char.IsAsciiHexDigitLower);

    public string? Proof(string? challenge)
    {
        if (challenge is not { Length: 48 } || !challenge.All(char.IsAsciiHexDigitLower)) return null;
        return Convert.ToHexStringLower(HMACSHA256.HashData(owner,
            Encoding.ASCII.GetBytes(challenge + ":" + Instance)));
    }

    public bool Authorize(HttpRequest request, bool ownerOnly = false)
    {
        var auth = request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) || !IsSecret(auth[7..])) return false;
        var token = auth[7..];
        if (request.Headers["X-Longe-Client"] == "lg")
            return CryptographicOperations.FixedTimeEquals(owner, Encoding.ASCII.GetBytes(token));
        if (ownerOnly || request.Headers["X-Longe-Client"] != "ui") return false;
        lock (sync) return sessions.TryGetValue(token, out var expires) && clock.GetUtcNow() < expires;
    }

    public string? Issue()
    {
        lock (sync) return Add(tickets, TimeSpan.FromMinutes(1));
    }

    public string? Exchange(string? ticket)
    {
        if (!IsSecret(ticket)) return null;
        lock (sync)
        {
            if (!tickets.Remove(ticket!, out var expires) || clock.GetUtcNow() >= expires) return null;
            return Add(sessions, TimeSpan.FromHours(8));
        }
    }

    private string? Add(Dictionary<string, DateTimeOffset> map, TimeSpan ttl)
    {
        var now = clock.GetUtcNow();
        foreach (var key in map.Where(p => p.Value <= now).Select(p => p.Key).ToArray())
            map.Remove(key);
        if (map.Count >= 256) return null;
        var token = DevelopmentProfile.Secret();
        map.Add(token, now + ttl);
        return token;
    }
}
