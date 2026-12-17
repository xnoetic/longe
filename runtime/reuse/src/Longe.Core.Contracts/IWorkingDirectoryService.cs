namespace Longe.Core;

/// <summary>A validated effective directory and any recovery performed while resolving it.</summary>
public sealed record WorkingDirectoryResolution(string Cwd, bool Recovered, string? RecoveryReason = null);

/// <summary>Reads and changes the effective working directory of an exact live session.</summary>
public interface IWorkingDirectoryService
{
    /// <summary>Gets the recorded directory for the ambient session without validating or recovering it.</summary>
    string? EffectiveCwd { get; }

    /// <summary>Gets the recorded directory for <paramref name="session"/> without filesystem access.</summary>
    string? Get(ISession session);

    /// <summary>Validates the selected directory, recovering to the immutable header base if needed.</summary>
    ValueTask<WorkingDirectoryResolution> ResolveAsync(ISession session, CancellationToken cancellation = default);

    /// <summary>Validates and commits a directory change for <paramref name="session"/>.</summary>
    ValueTask<WorkingDirectoryResolution> ChangeDirectoryAsync(
        ISession session,
        string path,
        CancellationToken cancellation = default);

    /// <summary>Validates and commits a directory change for the exact live Agent.</summary>
    ValueTask<WorkingDirectoryResolution> ChangeDirectoryAsync(
        IAgent agent,
        string path,
        CancellationToken cancellation = default);
}

/// <summary>Raised when neither the selected working directory nor its immutable base is available.</summary>
public sealed class WorkingDirectoryUnavailableException(string? effectiveCwd, string? baseCwd)
    : IOException("The session has no available working directory."), IToolStructuredFailure
{
    /// <summary>Stable error code when no working directory is available.</summary>
    public const string ErrorCodeValue = "WORKING_DIRECTORY_UNAVAILABLE";

    /// <summary>Gets the selected directory that could not be resolved.</summary>
    public string? EffectiveCwd { get; } = effectiveCwd;

    /// <summary>Gets the immutable base directory that could not be resolved.</summary>
    public string? BaseCwd { get; } = baseCwd;

    /// <inheritdoc />
    public string ErrorName => "WorkingDirectoryError";

    /// <inheritdoc />
    public string ErrorCode => ErrorCodeValue;
}
