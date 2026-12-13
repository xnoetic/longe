namespace Cordis.Loader;

/// <summary>
/// The inactive outcome of one composition row at startup-audit time
/// (upstream <c>InactiveEntry['outcome']</c>): activation failures and
/// still-pending service waits stay distinct for presentation.
/// </summary>
public abstract record StartupEntryOutcome
{
    private StartupEntryOutcome()
    {
    }

    /// <summary>
    /// The row's activation failed. <paramref name="Phase"/> carries an
    /// optional failure-stage label (upstream <c>phase</c>, e.g.
    /// <c>disabled expression failed</c>); the error itself is the recorded
    /// mount or activation rejection.
    /// </summary>
    public sealed record Failed(Exception Error, string? Phase = null) : StartupEntryOutcome;

    /// <summary>
    /// The row is mounted but still waiting for injected services.
    /// <paramref name="Missing"/> lists the declared service keys not currently
    /// published; an empty list renders as <c>unknown</c>.
    /// </summary>
    public sealed record Pending(IReadOnlyList<string> Missing) : StartupEntryOutcome;
}

/// <summary>
/// Inactive plugin metadata without retaining its handle or fiber
/// (upstream <c>StartupEntryDiagnostic</c>).
/// </summary>
public sealed record StartupEntryDiagnostic
{
    /// <summary>The composition row id.</summary>
    public required string Id { get; init; }

    /// <summary>The catalog plugin name (upstream <c>module</c>).</summary>
    public required string Module { get; init; }

    /// <summary>Whether the row belongs to the host's required-entry set.</summary>
    public required bool Required { get; init; }

    /// <summary>
    /// The row fiber's phase name at audit time (upstream <c>fiberState</c>);
    /// <see langword="null"/> when the row never produced a handle.
    /// </summary>
    public required string? FiberState { get; init; }

    /// <summary>Activation failure or pending-service outcome.</summary>
    public required StartupEntryOutcome Outcome { get; init; }
}

/// <summary>
/// One startup warning or error record captured during boot
/// (upstream <c>StartupLogRecord</c>).
/// </summary>
public sealed record StartupLogRecord(
    DateTimeOffset Timestamp,
    string Name,
    string Type,
    string Message);

/// <summary>
/// Root configuration path plus the startup log records collected while the
/// tree mounted; attached to <see cref="StartupException.Startup"/> after the
/// failed context was disposed (upstream <c>startup</c>).
/// </summary>
public sealed record StartupDiagnosticsCapture(
    string ConfigurationPath,
    IReadOnlyList<StartupLogRecord> Messages);

/// <summary>
/// Startup audit failure carrying inactive plugin metadata and the original
/// failures as its cause (upstream <c>StartupError</c>). The host attaches
/// <see cref="Startup"/> after disposing the failed tree, then reports it.
/// </summary>
public sealed class StartupException : Exception
{
    /// <summary>
    /// Creates the audit failure. When any entry failed (rather than merely
    /// pending), the inner exception is an <see cref="AggregateException"/>
    /// named <c>Plugin activation failures</c> holding every original error —
    /// upstream's <c>cause: AggregateError</c>.
    /// </summary>
    /// <param name="message">The concise terminal diagnostic.</param>
    /// <param name="entries">Inactive plugin metadata and original failure values.</param>
    public StartupException(string message, IReadOnlyList<StartupEntryDiagnostic> entries)
        : base(message, BuildCause(entries))
    {
        Entries = entries;
    }

    /// <summary>Inactive plugin metadata and original failure values.</summary>
    public IReadOnlyList<StartupEntryDiagnostic> Entries { get; }

    /// <summary>Root configuration and startup logs, attached by the host after disposal.</summary>
    public StartupDiagnosticsCapture? Startup { get; set; }

    private static AggregateException? BuildCause(IReadOnlyList<StartupEntryDiagnostic> entries)
    {
        var failures = entries
            .Select(entry => (entry.Outcome as StartupEntryOutcome.Failed)?.Error)
            .OfType<Exception>()
            .ToArray();
        return failures.Length == 0
            ? null
            : new AggregateException("Plugin activation failures", failures);
    }
}

/// <summary>
/// Startup-diagnostic text builders mirroring upstream
/// <c>packages/boot/app-boot</c> audit formatters and
/// <c>apps/cli startup-diagnostics.ts</c>.
/// </summary>
public static class StartupDiagnostics
{
    /// <summary>
    /// Render plugin stacks, nested causes, and aggregate member failures once
    /// per error (upstream <c>formatActivationError</c>). Each visited error
    /// contributes one <c>Type: message</c> line plus its stack; shared causes
    /// are deduplicated.
    /// </summary>
    public static string FormatActivationError(object? error)
    {
        var details = new List<string>();
        var seen = new HashSet<Exception>();
        Visit(error, details, seen);
        return string.Join('\n', details);

        static void Visit(object? value, List<string> details, HashSet<Exception> seen)
        {
            if (value is not Exception failure)
            {
                details.Add(value?.ToString() ?? "null");
                return;
            }

            if (!seen.Add(failure))
            {
                return;
            }

            // upstream prints err.stack ("Error: msg\n at ..."); the .NET block
            // equivalent is "Type: message" plus the stack trace without the
            // automatic inner-chain expansion of ToString().
            details.Add(FormatErrorBlock(failure));
            if (failure.InnerException is { } inner)
            {
                Visit(inner, details, seen);
            }

            if (failure is AggregateException aggregate)
            {
                foreach (var member in aggregate.InnerExceptions)
                {
                    Visit(member, details, seen);
                }
            }
        }
    }

    /// <summary>One <c>Type: message\nstack</c> block (upstream <c>err.stack ?? err.message</c>).</summary>
    public static string FormatErrorBlock(Exception error)
        => error.StackTrace is { Length: > 0 } stack
            ? $"{error.GetType().Name}: {error.Message}\n{stack}"
            : $"{error.GetType().Name}: {error.Message}";

    /// <summary>Render one failed row's original error and activation phase (upstream <c>failureDetail</c>).</summary>
    public static string FailureDetail(StartupEntryOutcome.Failed outcome)
        => $"{(outcome.Phase is null ? "" : $"{outcome.Phase}: ")}{FormatActivationError(outcome.Error)}";

    /// <summary>
    /// Stable per-entry text for reload comparisons and optional warnings
    /// (upstream <c>inactiveDiagnostic</c>).
    /// </summary>
    public static string InactiveDiagnostic(StartupEntryDiagnostic entry)
    {
        var detail = entry.Outcome switch
        {
            StartupEntryOutcome.Failed failed => FailureDetail(failed),
            StartupEntryOutcome.Pending pending =>
                $"pending (waiting for {(pending.Missing.Count == 1 ? "service" : "services")}: " +
                $"{(pending.Missing.Count == 0 ? "unknown" : string.Join(", ", pending.Missing))})",
            _ => throw new ArgumentOutOfRangeException(nameof(entry)),
        };
        return $"{entry.Id} ({entry.Module}): {detail}";
    }

    /// <summary>
    /// Render optional-only warnings without changing startup policy
    /// (upstream <c>activationDiagnostic</c>).
    /// </summary>
    public static string ActivationDiagnostic(string binName, IReadOnlyList<StartupEntryDiagnostic> failures)
    {
        var noun = failures.Count == 1 ? "entry" : "entries";
        return $"{binName}: warning: {failures.Count} {noun} did not activate\n" +
            $"{string.Join('\n', failures.Select(InactiveDiagnostic))}\n";
    }

    /// <summary>
    /// Group startup failures and pending services, marking every required
    /// entry (upstream <c>startupDiagnostic</c>). The pending table is sorted
    /// required-first with stable ordering; failed entries keep discovery order.
    /// </summary>
    public static string StartupDiagnosticText(string binName, IReadOnlyList<StartupEntryDiagnostic> failures)
    {
        var requiredCount = failures.Count(entry => entry.Required);
        var lines = new List<string>
        {
            $"{binName}: startup failed: {requiredCount} required " +
            $"{(requiredCount == 1 ? "plugin" : "plugins")} did not activate",
        };
        var failed = failures
            .Where(entry => entry.Outcome is StartupEntryOutcome.Failed)
            .ToList();
        var pending = failures
            .Where(entry => entry.Outcome is StartupEntryOutcome.Pending)
            .OrderByDescending(entry => entry.Required)
            .ToList();
        string Label(StartupEntryDiagnostic entry) => $"{entry.Id}{(entry.Required ? " (required)" : "")}";
        if (failed.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add($"Failed plugins ({failed.Count}):");
            foreach (var entry in failed)
            {
                lines.Add($"  {Label(entry)}");
                lines.Add($"    Package: {entry.Module}");
                foreach (var line in FailureDetail((StartupEntryOutcome.Failed)entry.Outcome).Split('\n'))
                {
                    lines.Add($"    {line}");
                }
            }
        }

        if (pending.Count > 0)
        {
            var width = Math.Max("Plugin".Length, pending.Max(entry => Label(entry).Length)) + 2;
            lines.Add(string.Empty);
            lines.Add($"Plugins waiting for services ({pending.Count}):");
            lines.Add($"  {"Plugin".PadRight(width)}Missing services");
            foreach (var entry in pending)
            {
                var missing = ((StartupEntryOutcome.Pending)entry.Outcome).Missing;
                lines.Add($"  {Label(entry).PadRight(width)}{(missing.Count == 0 ? "unknown" : string.Join(", ", missing))}");
            }
        }

        return string.Join('\n', lines);
    }
}
