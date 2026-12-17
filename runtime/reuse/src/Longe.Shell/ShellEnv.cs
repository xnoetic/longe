namespace Longe.Shell;

/// <summary>Environment variable name prefix managed by <see cref="IShellEnvRegistry"/>.</summary>
public static class ShellEnv
{
    /// <summary>Managed key prefix; contributor keys must start with it.</summary>
    public const string Prefix = "LONGE_";

    /// <summary>Longe home directory fact.</summary>
    public const string Home = "LONGE_HOME";

    /// <summary>Marker key asserting the managed shell namespace is present.</summary>
    public const string Shell = "LONGE_SHELL";

    /// <summary>Calling session's identifier.</summary>
    public const string SessionId = "LONGE_SESSION_ID";

    /// <summary>Active launcher profile name (profile-driven launches only).</summary>
    public const string Profile = "LONGE_PROFILE";

    /// <summary>Active launcher profile directory (profile-driven launches only).</summary>
    public const string ProfileDir = "LONGE_PROFILE_DIR";
}

/// <summary>Model-visible metadata for one managed <c>LONGE_*</c> environment variable.</summary>
/// <param name="Description">Concise description of the environment fact represented by the variable.</param>
public sealed record ShellEnvVariable(string Description);

/// <summary>
/// One shell tool execution visible to environment contributors.
/// </summary>
/// <param name="SessionId">Identifier of the session issuing the tool call; absent outside an agent session.</param>
public sealed record ShellEnvExecution(string? SessionId);

/// <summary>
/// A plugin contribution to the managed environment of each model shell call.
/// Declared keys make ownership conflicts detectable before the first command;
/// <see cref="Resolve"/> computes only the values available for the current execution.
/// </summary>
/// <param name="Name">Stable contributor name used in diagnostics and duplicate detection.</param>
/// <param name="Variables">Complete set of <c>LONGE_*</c> keys this contributor may return.</param>
/// <param name="Resolve">
/// Resolver computing this contributor's available values for one tool execution;
/// the partial map may only contain keys declared in <paramref name="Variables"/>.
/// </param>
public sealed record ShellEnvContributor(
    string Name,
    IReadOnlyDictionary<string, ShellEnvVariable> Variables,
    Func<ShellEnvExecution, IReadOnlyDictionary<string, string>> Resolve);

/// <summary>An enumerable declaration returned by <see cref="IShellEnvRegistry.List"/>.</summary>
/// <param name="Contributor">Contributor that owns the variable.</param>
/// <param name="Key">Declared <c>LONGE_*</c> environment variable name.</param>
/// <param name="Description">Variable description.</param>
public sealed record ShellEnvVariableInfo(string Contributor, string Key, string Description);

/// <summary>
/// Registry for trusted, per-execution <c>LONGE_*</c> variables consumed by the
/// model-facing shell tools (<c>bash</c>/<c>pwsh</c>). The namespace is rebuilt
/// for every model shell call: ambient <c>LONGE_*</c> values are discarded by
/// the executor, then the registry's current snapshot is injected. Built-in
/// shell facts remain owned by the registry itself while plugins can register
/// additional, enumerable facts with effect-scoped disposal.
/// </summary>
public interface IShellEnvRegistry
{
    /// <summary>
    /// Register one environment contributor. Names and keys are unique; built-in
    /// keys are reserved. The caller binds the returned handle to its effect
    /// scope so the contribution unregisters with the calling plugin.
    /// </summary>
    /// <param name="contributor">Declared key ownership and per-execution resolver.</param>
    /// <returns>The handle that unregisters this exact contribution.</returns>
    IDisposable Register(ShellEnvContributor contributor);

    /// <summary>
    /// Build the trusted <c>LONGE_*</c> snapshot for one shell tool execution.
    /// </summary>
    /// <param name="execution">The current tool execution.</param>
    /// <returns>An environment overlay containing built-ins and current contributions.</returns>
    IReadOnlyDictionary<string, string> Collect(ShellEnvExecution execution);

    /// <summary>
    /// Enumerate plugin-contributed variables without executing their resolvers.
    /// </summary>
    /// <returns>Declarations sorted by environment variable name.</returns>
    IReadOnlyList<ShellEnvVariableInfo> List();
}
