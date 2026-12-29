using System.Text.Json;

namespace Longe.Core;

/// <summary>R-77. Persisted per-profile developer-mode loopback origin allowlist.
/// Stored separately from <c>developer-mode.json</c> so older Host readers never reject unknown fields.</summary>
public sealed record AppNetworkLoopbackRecord(string[] Origins)
{
    public const string File = "app-network-loopback.json";
}

/// <summary>R-77. Reads and writes the per-origin developer-mode loopback allowlist.
/// Fail-closed: missing or unreadable file yields an empty allowlist.</summary>
public static class AppNetworkLoopbackStore
{
    public const int MaxOrigins = 32;

    public static string[] Read(string home)
    {
        try
        {
            if (!DevelopmentProfile.Stored(home, AppNetworkLoopbackRecord.File)) return [];
            var value = DevelopmentProfile.Load<AppNetworkLoopbackRecord>(home, AppNetworkLoopbackRecord.File, 64 * 1024);
            if (value.Origins is not { Length: <= MaxOrigins }) return [];
            if (value.Origins.Any(o => !AppNetworkPolicy.IsLoopbackOrigin(o))) return [];
            return value.Origins.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }
        catch (Exception error) when (error is IOException or JsonException or
            UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return [];
        }
    }

    public static string[] Write(string home, IEnumerable<string> origins, StorageHealth? storage = null)
    {
        var clean = origins.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if (clean.Length > MaxOrigins || clean.Any(o => !AppNetworkPolicy.IsLoopbackOrigin(o)))
            throw new HostError("BAD_INPUT", 400);
        try
        {
            DevelopmentProfile.Store(home, AppNetworkLoopbackRecord.File, new AppNetworkLoopbackRecord(clean));
        }
        catch (Exception error) when (storage?.Report(error, "applications") == true)
        {
            throw;
        }
        return clean;
    }
}
