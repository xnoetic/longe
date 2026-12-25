using Longe.Core;
using System.Security.Cryptography;
using System.Text;

namespace Longe.Host;

internal sealed record SessionGrant(string Session, DateTimeOffset ExpiresAt, int ExpiresInSeconds);

// Debug owner and short-lived UI sessions share the same subject, never the same bearer credential.
// In production mode (R-51, R-54), owner is null: lg, owner-key challenge proofs and HTTP ticket/shutdown
// routes are permanently disabled. In-memory tickets work once. Closing this process revokes all tokens.
internal sealed class LocalAccess
{
    private readonly byte[]? owner;
    private readonly TimeProvider clock;
    private readonly TimeSpan sessionTtl;
    private readonly Lock sync = new();
    private readonly Dictionary<string, (DateTimeOffset Expires, string? ViewId)> tickets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> sessions = new(StringComparer.Ordinal);
    private Func<string, bool>? isViewLive;

    public string Instance { get; } = Guid.NewGuid().ToString("N");
    public bool IsProduction => owner is null;

    public void BindViewLiveness(Func<string, bool> check)
    {
        lock (sync) isViewLive = check;
    }

    public LocalAccess(string home, TimeProvider time, TimeSpan? sessionTtl = null)
    {
        clock = time;
        this.sessionTtl = sessionTtl ?? TimeSpan.FromHours(8);
        owner = DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64);
        if (!IsSecret(Encoding.ASCII.GetString(owner))) throw new IOException("Invalid owner key.");
    }

    /// <summary>R-51, R-54. Production access mode without owner.key or lg credentials.</summary>
    public LocalAccess(TimeProvider time, TimeSpan? sessionTtl = null)
    {
        clock = time;
        this.sessionTtl = sessionTtl ?? TimeSpan.FromHours(8);
        owner = null;
    }

    private static bool IsSecret(string? s) =>
        s is { Length: 64 } && s.All(char.IsAsciiHexDigitLower);

    public string? Proof(string? challenge)
    {
        if (owner is null) return null;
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
            return owner is not null && CryptographicOperations.FixedTimeEquals(owner, Encoding.ASCII.GetBytes(token));
        if (ownerOnly || request.Headers["X-Longe-Client"] != "ui") return false;
        lock (sync) return sessions.TryGetValue(token, out var expires) && clock.GetUtcNow() < expires;
    }

    /// <summary>R-36. The same UI session as a request's bearer credential, for a socket that cannot carry one.</summary>
    public bool Admits(string? session)
    {
        if (!IsSecret(session)) return false;
        lock (sync) return sessions.TryGetValue(session!, out var expires) && clock.GetUtcNow() < expires;
    }

    public string? Issue()
    {
        lock (sync) return AddTicket(TimeSpan.FromMinutes(1), null);
    }

    public string? IssueForView(string viewId)
    {
        lock (sync) return AddTicket(TimeSpan.FromMinutes(1), viewId);
    }

    public void RevokeViewTickets(string viewId)
    {
        lock (sync)
        {
            foreach (var key in tickets.Where(p => string.Equals(p.Value.ViewId, viewId, StringComparison.Ordinal))
                         .Select(p => p.Key).ToArray())
                tickets.Remove(key);
        }
    }

    public string? Exchange(string? ticket) => ExchangeSession(ticket)?.Session;

    public SessionGrant? ExchangeSession(string? ticket)
    {
        if (!IsSecret(ticket)) return null;
        Func<string, bool>? check;
        string? viewId;
        lock (sync)
        {
            if (!tickets.Remove(ticket!, out var entry) || clock.GetUtcNow() >= entry.Expires) return null;
            viewId = entry.ViewId;
            check = isViewLive;
            if (viewId == null || check == null) return Add(sessions, sessionTtl);
        }
        // S-10 / R-15. A ticket bound to a revoked or closed view cannot be exchanged for a UI session.
        if (!check(viewId)) return null;
        lock (sync) return Add(sessions, sessionTtl);
    }

    private string? AddTicket(TimeSpan ttl, string? viewId)
    {
        var now = clock.GetUtcNow();
        foreach (var key in tickets.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray())
            tickets.Remove(key);
        if (tickets.Count >= 256) return null;
        var token = DevelopmentProfile.Secret();
        tickets.Add(token, (now + ttl, viewId));
        return token;
    }

    private SessionGrant? Add(Dictionary<string, DateTimeOffset> map, TimeSpan ttl)
    {
        var now = clock.GetUtcNow();
        foreach (var key in map.Where(p => p.Value <= now).Select(p => p.Key).ToArray())
            map.Remove(key);
        if (map.Count >= 256) return null;
        var token = DevelopmentProfile.Secret();
        var expiresAt = now + ttl;
        map.Add(token, expiresAt);
        return new SessionGrant(token, expiresAt, Math.Max(1, (int)Math.Floor(ttl.TotalSeconds)));
    }
}
