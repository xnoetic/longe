using Longe.Agent;
using Longe.Core;
using System.Security.Cryptography;
using System.Text;

namespace Longe.Host;

internal sealed record SessionGrant(string Session, DateTimeOffset ExpiresAt, int ExpiresInSeconds);

// Debug owner and short-lived UI sessions share the same subject, never the same bearer credential.
// In production mode (R-61, R-64), owner is null: lg, owner-key challenge proofs and HTTP ticket/shutdown
// routes are permanently disabled. In-memory tickets work once. Closing this process revokes all tokens.
// M18 Q6 (#428): Independent LocalCliAdmin identity (cli-admin.key, 0600) is separate from owner.key / lg,
// enabled strictly when sandbox read-deny is verified, and scoped exclusively to the 7.2 closed admin routes.
internal sealed class LocalAccess
{
    public const string CliAdminKeyFileName = "cli-admin.key";

    private readonly string? profileHome;
    private readonly byte[]? owner;
    private readonly TimeProvider clock;
    private readonly TimeSpan sessionTtl;
    private readonly Func<bool> readDenyVerified;
    private readonly Lock sync = new();
    private readonly Dictionary<string, (DateTimeOffset Expires, string? ViewId)> tickets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> sessions = new(StringComparer.Ordinal);
    private byte[]? cliAdminKey;
    private Func<string, bool>? isViewLive;

    public string Instance { get; } = Guid.NewGuid().ToString("N");
    public bool IsProduction => owner is null;
    public bool CliAdminEnabled { get { lock (sync) return cliAdminKey is not null && readDenyVerified(); } }

    public void BindViewLiveness(Func<string, bool> check)
    {
        lock (sync) isViewLive = check;
    }

    public LocalAccess(string home, TimeProvider time, TimeSpan? sessionTtl = null, Func<bool>? readDenyCheck = null)
    {
        profileHome = Path.GetFullPath(home);
        clock = time;
        this.sessionTtl = sessionTtl ?? TimeSpan.FromHours(8);
        readDenyVerified = readDenyCheck ?? (() => CommandSandbox.ReadDenyAvailable);
        owner = DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64);
        if (!IsSecret(Encoding.ASCII.GetString(owner))) throw new IOException("Invalid owner key.");
        TryLoadOrCreateCliAdminKeyLocked(createIfMissing: readDenyVerified());
    }

    /// <summary>R-61, R-64. Production access mode without owner.key or lg credentials.</summary>
    public LocalAccess(TimeProvider time, TimeSpan? sessionTtl = null, string? home = null, Func<bool>? readDenyCheck = null)
    {
        profileHome = string.IsNullOrWhiteSpace(home) ? null : Path.GetFullPath(home);
        clock = time;
        this.sessionTtl = sessionTtl ?? TimeSpan.FromHours(8);
        readDenyVerified = readDenyCheck ?? (() => CommandSandbox.ReadDenyAvailable);
        owner = null;
        if (profileHome is not null)
            TryLoadOrCreateCliAdminKeyLocked(createIfMissing: readDenyVerified());
    }

    private static bool IsSecret(string? s) =>
        s is { Length: 64 } && s.All(char.IsAsciiHexDigitLower);

    internal static bool IsClosedCliAdminRoute(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return false;
        var p = rawPath.TrimEnd('/').ToLowerInvariant();
        if (p == "/api/daemon" || p.StartsWith("/api/daemon/", StringComparison.Ordinal)) return true;
        if (p == "/api/projects" || p == "/api/projects/remove") return true;
        if (p == "/api/models/providers" || p == "/api/models/key/set" || p == "/api/models/key/clear") return true;
        // M18 (#429): Client CLI (`longe connect`, `longe hosts`, `longe host remove/set-address`)
        // may manage only the local known-hosts registry; never workbench forwarding or event streams.
        if (p == "/api/remote-bridge/hosts" || p == "/api/remote-bridge/pair") return true;
        if (p.StartsWith("/api/remote-bridge/hosts/", StringComparison.Ordinal) &&
            (p.EndsWith("/address", StringComparison.Ordinal) || p.EndsWith("/remove", StringComparison.Ordinal)))
            return true;
        return false;
    }

    private void TryLoadOrCreateCliAdminKeyLocked(bool createIfMissing)
    {
        if (profileHome is null) return;
        var path = Path.Combine(profileHome, CliAdminKeyFileName);
        try
        {
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path, Encoding.ASCII).Trim();
                if (IsSecret(text))
                {
                    cliAdminKey = Encoding.ASCII.GetBytes(text);
                    return;
                }
            }
            if (!createIfMissing) return;
            var fresh = DevelopmentProfile.Secret();
            Directory.CreateDirectory(profileHome);
            DevelopmentProfile.Write(profileHome, CliAdminKeyFileName, Encoding.ASCII.GetBytes(fresh));
            cliAdminKey = Encoding.ASCII.GetBytes(fresh);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            cliAdminKey = null;
        }
    }

    /// <summary>
    /// M18 Q6 (#428): the old key stops working first, in memory and on disk, whatever happens next.
    /// True: a new key is in place. False: CLI administration is now off. Throws when the old file is still there.
    /// </summary>
    public bool RotateCliAdminKey()
    {
        lock (sync)
        {
            if (cliAdminKey is not null) CryptographicOperations.ZeroMemory(cliAdminKey);
            cliAdminKey = null;
            if (profileHome is null) return false;
            var path = Path.Combine(profileHome, CliAdminKeyFileName);
            File.Delete(path);
            if (!readDenyVerified()) return false;
            var fresh = DevelopmentProfile.Secret();
            DevelopmentProfile.Write(profileHome, CliAdminKeyFileName, Encoding.ASCII.GetBytes(fresh));
            cliAdminKey = Encoding.ASCII.GetBytes(fresh);
            return true;
        }
    }

    public string? Proof(string? challenge)
    {
        if (owner is null) return null;
        if (challenge is not { Length: 48 } || !challenge.All(char.IsAsciiHexDigitLower)) return null;
        return Convert.ToHexStringLower(HMACSHA256.HashData(owner,
            Encoding.ASCII.GetBytes(challenge + ":" + Instance)));
    }

    /// <summary>
    /// M18 (#428). Lets the CLI check this process before it sends cli-admin.key, in production too.
    /// The prefix keeps this answer apart from the owner proof.
    /// </summary>
    public string? CliAdminProof(string? challenge)
    {
        if (challenge is not { Length: 48 } || !challenge.All(char.IsAsciiHexDigitLower)) return null;
        lock (sync)
        {
            if (cliAdminKey is null || !readDenyVerified()) return null;
            return Convert.ToHexStringLower(HMACSHA256.HashData(cliAdminKey,
                Encoding.ASCII.GetBytes("cli-admin:" + challenge + ":" + Instance)));
        }
    }

    public bool Authorize(HttpRequest request, bool ownerOnly = false)
    {
        var auth = request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) || !IsSecret(auth[7..])) return false;
        var token = auth[7..];
        var client = request.Headers["X-Longe-Client"].ToString();
        if (client == "lg")
            return owner is not null && CryptographicOperations.FixedTimeEquals(owner, Encoding.ASCII.GetBytes(token));
        if (client == "cli-admin")
        {
            if (ownerOnly || !IsClosedCliAdminRoute(request.Path.Value)) return false;
            lock (sync)
            {
                return cliAdminKey is not null && readDenyVerified() &&
                       CryptographicOperations.FixedTimeEquals(cliAdminKey, Encoding.ASCII.GetBytes(token));
            }
        }
        if (ownerOnly || client != "ui") return false;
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
