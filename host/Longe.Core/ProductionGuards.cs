namespace Longe.Core;

public sealed record GuardVerdict(bool Allowed, string Code, string Reason)
{
    public static readonly GuardVerdict Allow = new(true, "OK", "");
    public static GuardVerdict Deny(string code, string reason) => new(false, code, reason);
}

public sealed record ProductionLaunchOptions(int PipeOutFd, int PipeInFd, string Entry);

/// <summary>
/// S-62, R-64. Individually testable runtime production guards.
/// Note: Developer Mode (D-56 / D-101) is a user-facing product feature and is NOT blocked here.
/// Note: `longe-host _ suggest &lt;dir&gt;` (S-48) dispatches before these guards run.
/// </summary>
public static class ProductionGuards
{
    private static readonly HashSet<string> ForbiddenFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--dev", "--development", "--debug", "--dev-home", "--dev-port",
        "--port", "--no-guard", "--allow-dev-cert", "--owner-key",
        "--endpoint", "--profile", "--unsafe"
    };

    private static readonly string[] IgnoredEnvPrefixes = ["LONGE_DEV_", "DOTNET_", "ASPNETCORE_", "LONGE_TEST_"];

    private static readonly HashSet<string> AllowedSpawnEnvKeys = new(StringComparer.Ordinal)
    {
        "HOME", "PATH", "USER", "LOGNAME", "SHELL", "TMPDIR",
        "LANG", "LC_ALL", "LC_CTYPE", "TZ", "XDG_RUNTIME_DIR",
        "__CF_USER_TEXT_ENCODING", "LONGE_REVISION"
    };

    /// <summary>R-62. Clean environment whitelist used when spawning the production Host.</summary>
    public static Dictionary<string, string> ScrubEnvironment(IEnumerable<KeyValuePair<string, string>> inherited)
    {
        var clean = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in inherited)
        {
            if (IgnoredEnvPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (AllowedSpawnEnvKeys.Contains(key))
                clean[key] = value;
        }
        return clean;
    }

    /// <summary>R-64. Validates CLI flags for --production mode; rejects debug flags and arbitrary overrides.</summary>
    public static (GuardVerdict Verdict, ProductionLaunchOptions? Options) ParseProductionArgs(string[] args)
    {
        bool shellPipe = false;
        var flags = new HashSet<string>(StringComparer.Ordinal);
        int? pipeOut = null;
        int? pipeIn = null;
        string entry = "home";

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!flags.Add(arg))
                return (GuardVerdict.Deny("DEBUG_ARG_FORBIDDEN", "Duplicate launch argument."), null);
            if (arg == "--production") continue;
            if (arg == "--shell-pipe") { shellPipe = true; continue; }
            if (arg == "--pipe-out" && i + 1 < args.Length && TryParsePipeFd(args[++i], out var outFd))
            {
                pipeOut = outFd;
                continue;
            }
            if (arg == "--pipe-in" && i + 1 < args.Length && TryParsePipeFd(args[++i], out var inFd))
            {
                pipeIn = inFd;
                continue;
            }
            if (arg == "--entry" && i + 1 < args.Length)
            {
                var value = args[++i];
                if (value is not ("home" or "apps"))
                    return (GuardVerdict.Deny("DEBUG_ARG_FORBIDDEN", $"Invalid entry mode: {value}"), null);
                entry = value;
                continue;
            }
            if (ForbiddenFlags.Contains(arg) || arg.StartsWith("--dev-", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("--debug", StringComparison.OrdinalIgnoreCase))
                return (GuardVerdict.Deny("DEBUG_ARG_FORBIDDEN", $"Debug or override argument is forbidden in production: {arg}"), null);
            return (GuardVerdict.Deny("DEBUG_ARG_FORBIDDEN", $"Unexpected argument in production mode: {arg}"), null);
        }

        if (!flags.Contains("--production") || !shellPipe || pipeOut is null || pipeIn is null || pipeOut == pipeIn)
            return (GuardVerdict.Deny("PIPE_REQUIRED", "Production Host requires --shell-pipe with distinct --pipe-out and --pipe-in descriptors >= 3."), null);

        return (GuardVerdict.Allow, new ProductionLaunchOptions(pipeOut.Value, pipeIn.Value, entry));
    }

    private static bool TryParsePipeFd(string raw, out int fd) =>
        int.TryParse(raw, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out fd) && fd >= 3 && fd <= 1024;

    /// <summary>R-61, R-64. Rejects development profiles, owner.key, bad permissions, or newer format versions.</summary>
    public static GuardVerdict CheckProfileDirectory(string home)
    {
        try
        {
            _ = ProductionProfile.ReadAndValidateMarker(home);
            return GuardVerdict.Allow;
        }
        catch (ProductionProfileException ex)
        {
            return GuardVerdict.Deny(ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return GuardVerdict.Deny("READ_ONLY", "Profile directory is unreadable.");
        }
    }

    /// <summary>R-64. Rejects lg client impersonation and debug headers on every production HTTP request.</summary>
    public static GuardVerdict CheckRequestHeaders(string? clientHeader, string? challengeHeader, string? debugHeader, string? devHeader)
    {
        if (string.Equals(clientHeader, "lg", StringComparison.OrdinalIgnoreCase))
            return GuardVerdict.Deny("LG_FORBIDDEN", "lg client header is rejected in production mode.");
        if (!string.IsNullOrEmpty(challengeHeader))
            return GuardVerdict.Deny("DEBUG_HEADER_FORBIDDEN", "X-Longe-Challenge is rejected in production mode.");
        if (!string.IsNullOrEmpty(debugHeader))
            return GuardVerdict.Deny("DEBUG_HEADER_FORBIDDEN", "X-Longe-Debug is rejected in production mode.");
        if (!string.IsNullOrEmpty(devHeader))
            return GuardVerdict.Deny("DEBUG_HEADER_FORBIDDEN", "X-Longe-Dev is rejected in production mode.");
        return GuardVerdict.Allow;
    }

    /// <summary>R-64. Rejects owner-key HTTP endpoints in production mode (control goes exclusively over pipes).</summary>
    public static GuardVerdict CheckRouteAccess(string path, bool isProduction)
    {
        if (!isProduction) return GuardVerdict.Allow;
        var normalized = path.TrimEnd('/');
        if (normalized.Equals("/api/ticket", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("/api/shutdown", StringComparison.OrdinalIgnoreCase))
            return GuardVerdict.Deny("LG_ROUTE_FORBIDDEN", $"Route {normalized} is disabled in production mode.");
        return GuardVerdict.Allow;
    }

    /// <summary>
    /// R-64. Rejects development/self-signed host signing roots in production builds.
    /// Does not restrict user-enabled Developer Mode app packaging (D-56 / D-101).
    /// </summary>
    public static GuardVerdict CheckHostSigningTrust(bool isProduction, bool isDevelopmentCertificate)
    {
        if (isProduction && isDevelopmentCertificate)
            return GuardVerdict.Deny("DEV_CERT_FORBIDDEN", "Development host certificate is rejected in production mode.");
        return GuardVerdict.Allow;
    }

    /// <summary>R-64. Reports whether any development environment variable would contaminate a launch.</summary>
    public static GuardVerdict CheckEnvironmentClean(IReadOnlyDictionary<string, string?> env)
    {
        foreach (var (key, value) in env)
        {
            if (string.IsNullOrEmpty(value)) continue;
            if (IgnoredEnvPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                return GuardVerdict.Deny("DEV_ENV_FORBIDDEN", $"Development environment variable present: {key}");
        }
        return GuardVerdict.Allow;
    }
}
