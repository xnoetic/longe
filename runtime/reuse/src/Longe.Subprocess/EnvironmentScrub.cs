using System.Text.RegularExpressions;
using Longe.Http;

namespace Longe.Subprocess;

/// <summary>Shared environment policy for every harness-spawned child.</summary>
public static class EnvironmentScrub
{
    /// <summary>Prefix reserved for Longe-managed child environment facts.</summary>
    public const string LongePrefix = "LONGE_";

    private static readonly Regex Sensitive = new("KEY|PASSWORD|SECRET|TOKEN", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Returns the ambient parent environment minus credential-shaped names and
    /// minus all <c>LONGE_*</c> names. Explicit spec entries merge after this scrub.
    /// </summary>
    public static Dictionary<string, string> ScrubbedParentEnv()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            var key = (string)entry.Key;
            var value = entry.Value as string;
            if (value is null)
            {
                continue;
            }

            if (Sensitive.IsMatch(key) || key.StartsWith(LongePrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            env[key] = value;
        }

        return env;
    }

    /// <summary>
    /// Builds a child environment: explicit caller entries override the scrubbed
    /// parent. A string is a deliberate opt-in; <see langword="null"/> is a tombstone.
    /// Windows merges keys case-insensitively.
    /// </summary>
    /// <param name="extra">Explicit caller entries and tombstones.</param>
    public static Dictionary<string, string> ChildEnv(IReadOnlyDictionary<string, string?>? extra)
        => ChildEnv(
            extra,
            HttpChildTrustTier.TrustedHost,
            HttpEgressPolicy.SharedDefault.ChildEnvironment);

    /// <summary>
    /// Builds a child environment under an explicit trust tier and launch-time
    /// proxy authority. Explicit caller entries still merge last.
    /// </summary>
    public static Dictionary<string, string> ChildEnv(
        IReadOnlyDictionary<string, string?>? extra,
        HttpChildTrustTier trustTier,
        HttpChildEnvironmentPolicy proxyPolicy,
        bool inheritScrubbedEnvironment = true)
    {
        ArgumentNullException.ThrowIfNull(proxyPolicy);
        var parent = inheritScrubbedEnvironment
            ? ScrubbedParentEnv()
            : new Dictionary<string, string>(
                OperatingSystem.IsWindows()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal);
        var env = proxyPolicy.CreateEnvironment(parent, trustTier);
        if (extra is null)
        {
            return env;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var merged = new Dictionary<string, string>(env, comparer);
        foreach (var (key, value) in extra)
        {
            if (value is null)
            {
                merged.Remove(key);
            }
            else
            {
                merged[key] = value;
            }
        }

        return merged;
    }
}
