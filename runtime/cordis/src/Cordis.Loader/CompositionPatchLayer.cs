namespace Cordis.Loader;

/// <summary>One ordered caller patch plus its diagnostic source.</summary>
public sealed record CompositionPatchLayer
{
    /// <summary>Creates a source-aware caller patch layer.</summary>
    /// <param name="source">The file path or diagnostic label shown for this layer.</param>
    /// <param name="yaml">The UTF-8 YAML content supplied by the caller.</param>
    public CompositionPatchLayer(string source, string yaml)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(yaml);
        Source = source;
        Yaml = yaml;
    }

    /// <summary>Gets the file path or diagnostic label for this layer.</summary>
    public string Source { get; }

    /// <summary>Gets the YAML patch content.</summary>
    public string Yaml { get; }
}
