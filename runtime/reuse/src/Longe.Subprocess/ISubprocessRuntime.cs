namespace Longe.Subprocess;

/// <summary>
/// Process half of one execution world: executable lookup and fully specified
/// managed process trees. PTY is not part of this seam.
/// </summary>
public interface ISubprocessRuntime
{
    /// <summary>
    /// Resolves one configured executable. Absolute paths are verified; bare
    /// names search the scrubbed PATH. Relative paths containing separators are rejected.
    /// </summary>
    ValueTask<string> ResolveExecutableAsync(
        string command,
        IReadOnlyDictionary<string, string?>? environment = null,
        CancellationToken cancellation = default);

    /// <summary>
    /// Declares which <see cref="ProcessResourceEnvelope"/> ceilings this provider
    /// enforces on the current host. The default is
    /// <see cref="SubprocessEnvelopeSupport.None"/>: a provider that does not
    /// declare coverage refuses every enveloped spawn — the contract never
    /// degrades silently to an unenveloped process.
    /// </summary>
    SubprocessEnvelopeSupport EnvelopeSupport => SubprocessEnvelopeSupport.None;

    /// <summary>Starts one managed child process from a fully specified spec.</summary>
    ISubprocessHandle Spawn(SubprocessSpawnSpec spec);
}
