using System.Globalization;
using Longe.Worker.Policy;

namespace Longe.Worker.Routines;

// F-5, S-12, R-11. Deployment configuration, rejected at startup when malformed:
//   LongeWorker:EmploymentStatus:EndpointUrl / ServiceToken / TimeoutSeconds
//   LongeWorker:Routines:Enabled / PollIntervalSeconds / MaxConcurrentRuns
public static class WorkerRoutineConfiguration
{
    public static void Apply(WorkerOptions options, IConfiguration configuration, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(options);
        var employment = configuration.GetSection("LongeWorker:EmploymentStatus");
        if (employment["EndpointUrl"] is { Length: > 0 } url)
        {
            options.EmploymentStatus.Endpoint = WorkerEndpointPolicy.Validate(url.Trim(), out var reason)
                ?? throw new InvalidOperationException($"LongeWorker:EmploymentStatus:EndpointUrl is not allowed: {reason}");
        }
        options.EmploymentStatus.ServiceAssertionToken = employment["ServiceToken"];
        if (PositiveInt(employment, "TimeoutSeconds") is { } timeout)
            options.EmploymentStatus.Timeout = TimeSpan.FromSeconds(timeout);
        // Only a development host may stand in for the enterprise with its own account table.
        options.EmploymentStatus.AllowLocalAccountFallback = isDevelopment;

        var routines = configuration.GetSection("LongeWorker:Routines");
        if (routines["Enabled"] is { Length: > 0 } enabled)
        {
            options.Routines.Enabled = bool.TryParse(enabled, out var value)
                ? value
                : throw new InvalidOperationException("LongeWorker:Routines:Enabled must be true or false.");
        }
        if (PositiveInt(routines, "PollIntervalSeconds") is { } poll)
            options.Routines.PollInterval = TimeSpan.FromSeconds(poll);
        if (PositiveInt(routines, "MaxConcurrentRuns") is { } concurrent)
            options.Routines.MaxConcurrentRuns = concurrent;
    }

    private static int? PositiveInt(IConfigurationSection section, string key)
    {
        if (section[key] is not { Length: > 0 } text)
            return null;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value is > 0 and <= 86400
            ? value
            : throw new InvalidOperationException($"{section.Path}:{key} must be a whole number from 1 to 86400.");
    }
}
