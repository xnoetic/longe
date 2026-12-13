namespace Cordis.Loader;

/// <summary>
/// Thrown when a composition document cannot be rendered, mounted, replaced,
/// or rolled back: invalid YAML, patch ordering errors, unknown plugin names,
/// include cycles, unresolved environment variables, plugin config validation,
/// and runtime lifecycle failures are reported through this type.
/// </summary>
public sealed class CompositionException : Exception
{
    /// <summary>Initializes an exception with the composition failure message.</summary>
    /// <param name="message">The message that describes the failure.</param>
    public CompositionException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes an exception with the composition failure message and cause.</summary>
    /// <param name="message">The message that describes the failure.</param>
    /// <param name="inner">The exception that caused the composition failure.</param>
    public CompositionException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
