namespace Cordis.Scripting;

/// <summary>
/// Thrown when dynamic plugin source fails to compile, or when the compiled
/// assembly does not contain exactly one usable plugin type.
/// </summary>
public sealed class ScriptCompilationException : Exception
{
    /// <summary>Initializes an exception with the compilation failure message.</summary>
    /// <param name="message">The message that describes the failure.</param>
    public ScriptCompilationException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes an exception with the compilation failure message and cause.</summary>
    /// <param name="message">The message that describes the failure.</param>
    /// <param name="inner">The exception that caused the compilation failure.</param>
    public ScriptCompilationException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
