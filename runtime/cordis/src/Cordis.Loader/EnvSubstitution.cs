using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Cordis.Loader;

/// <summary>
/// One distinct <c>${VAR}</c>/<c>${VAR:-fallback}</c> occurrence class in a
/// previewed document: the effective value is the environment value when set,
/// otherwise the fallback, otherwise <see langword="null"/> (a substitution
/// error when the document is actually applied).
/// </summary>
/// <param name="Name">The variable name.</param>
/// <param name="Fallback">The <c>:-</c> fallback text, or <see langword="null"/> when absent.</param>
/// <param name="IsSet">Whether the resolver returned a value for <paramref name="Name"/>.</param>
/// <param name="Resolved">The value substitution would insert; <see langword="null"/> when neither set nor defaulted.</param>
public sealed record EnvSubstitutionVariable(
    string Name,
    string? Fallback,
    bool IsSet,
    string? Resolved);

/// <summary>
/// The non-mutating result of <see cref="EnvSubstitution.Preview"/>: either the
/// fully rendered YAML text, or the parse/substitution failure that applying
/// the same input would surface.
/// </summary>
/// <param name="ResolvedYaml">Rendered YAML after substitution; <see langword="null"/> on failure.</param>
/// <param name="Error">The failure message; <see langword="null"/> on success.</param>
/// <param name="Variables">Every distinct variable reference in first-occurrence order.</param>
public sealed record EnvSubstitutionPreview(
    string? ResolvedYaml,
    string? Error,
    IReadOnlyList<EnvSubstitutionVariable> Variables);

/// <summary>
/// Substitutes environment variables into scalar values of a composition
/// document: <c>${VAR}</c> inserts the variable's value (an unset variable is
/// an error), <c>${VAR:-default}</c> falls back to <c>default</c>. Keys are not
/// substituted. Each document or caller patch layer is expanded before its
/// rows are applied. A value alias that would modify a node used by a mapping
/// key is rejected.
/// </summary>
public static class EnvSubstitution
{
    private static readonly Regex Pattern = new(
        @"\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)(?::-(?<fallback>[^}]*))?\}",
        RegexOptions.Compiled);

    /// <summary>
    /// Previews substitution without touching any loaded composition: scans the
    /// raw text for variable references, resolves each distinct
    /// (name, fallback) pair once, then parses <paramref name="yaml"/> and runs
    /// the authoritative substitution on the fresh document so the rendered
    /// output is exactly what an apply would consume.
    /// </summary>
    /// <param name="yaml">The YAML text to preview.</param>
    /// <param name="resolve">Returns one variable value, or <see langword="null"/> when unset.</param>
    public static EnvSubstitutionPreview Preview(string yaml, Func<string, string?> resolve)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(resolve);

        var variables = new List<EnvSubstitutionVariable>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Pattern.Matches(yaml))
        {
            var name = match.Groups["name"].Value;
            var fallback = match.Groups["fallback"].Success ? match.Groups["fallback"].Value : null;
            // 同一 (name, fallback) 组合只列一次；同变量不同 fallback 保留为不同条目。
            var dedupeKey = fallback is null ? name : name + "\0" + fallback;
            if (!seen.Add(dedupeKey))
            {
                continue;
            }

            var value = resolve(name);
            variables.Add(new EnvSubstitutionVariable(name, fallback, value is not null, value ?? fallback));
        }

        try
        {
            using var reader = new StringReader(yaml);
            var stream = new YamlStream();
            stream.Load(reader);
            foreach (var document in stream.Documents)
            {
                Apply(document.RootNode, resolve);
            }

            var writer = new StringWriter();
            stream.Save(writer, assignAnchors: false);
            return new EnvSubstitutionPreview(writer.ToString(), null, variables);
        }
        catch (Exception failure) when (failure is CompositionException or YamlException)
        {
            return new EnvSubstitutionPreview(null, failure.Message, variables);
        }
    }

    /// <summary>Applies substitution in place and returns the same node.</summary>
    public static YamlNode Apply(YamlNode node)
        => Apply(node, Environment.GetEnvironmentVariable);

    /// <summary>Applies substitution with the supplied variable resolver.</summary>
    /// <param name="node">The YAML graph whose values are expanded.</param>
    /// <param name="resolve">Returns one variable value, or <see langword="null"/> when unset.</param>
    /// <returns>The same YAML node after substitution.</returns>
    public static YamlNode Apply(YamlNode node, Func<string, string?> resolve)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(resolve);
        ValidateAcyclicGraph(
            node,
            new HashSet<YamlNode>(ReferenceEqualityComparer.Instance),
            new HashSet<YamlNode>(ReferenceEqualityComparer.Instance));
        var mappingKeyNodes = new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);
        CollectMappingKeyNodes(
            node,
            mappingKeyNodes,
            new HashSet<YamlNode>(ReferenceEqualityComparer.Instance));
        WalkValues(
            node,
            mappingKeyNodes,
            new HashSet<YamlNode>(ReferenceEqualityComparer.Instance),
            resolve);
        return node;
    }

    private static void ValidateAcyclicGraph(
        YamlNode node,
        ISet<YamlNode> visiting,
        ISet<YamlNode> visited)
    {
        if (visited.Contains(node))
        {
            return;
        }

        if (!visiting.Add(node))
        {
            throw new CompositionException(
                "Environment substitution does not support cyclic YAML aliases.");
        }

        try
        {
            switch (node)
            {
                case YamlMappingNode map:
                    foreach (var (key, value) in map)
                    {
                        ValidateAcyclicGraph(key, visiting, visited);
                        ValidateAcyclicGraph(value, visiting, visited);
                    }

                    break;
                case YamlSequenceNode sequence:
                    foreach (var item in sequence)
                    {
                        ValidateAcyclicGraph(item, visiting, visited);
                    }

                    break;
            }

            visited.Add(node);
        }
        finally
        {
            visiting.Remove(node);
        }
    }

    private static void CollectMappingKeyNodes(
        YamlNode node,
        ISet<YamlNode> mappingKeyNodes,
        ISet<YamlNode> visited)
    {
        if (!visited.Add(node))
        {
            return;
        }

        switch (node)
        {
            case YamlMappingNode map:
                foreach (var (key, value) in map)
                {
                    CollectGraphNodes(key, mappingKeyNodes);
                    CollectMappingKeyNodes(key, mappingKeyNodes, visited);
                    CollectMappingKeyNodes(value, mappingKeyNodes, visited);
                }

                break;
            case YamlSequenceNode sequence:
                foreach (var item in sequence)
                {
                    CollectMappingKeyNodes(item, mappingKeyNodes, visited);
                }

                break;
        }
    }

    private static void CollectGraphNodes(YamlNode node, ISet<YamlNode> nodes)
    {
        if (!nodes.Add(node))
        {
            return;
        }

        switch (node)
        {
            case YamlMappingNode map:
                foreach (var (key, value) in map)
                {
                    CollectGraphNodes(key, nodes);
                    CollectGraphNodes(value, nodes);
                }

                break;
            case YamlSequenceNode sequence:
                foreach (var item in sequence)
                {
                    CollectGraphNodes(item, nodes);
                }

                break;
        }
    }

    private static void WalkValues(
        YamlNode node,
        ISet<YamlNode> mappingKeyNodes,
        ISet<YamlNode> visited,
        Func<string, string?> resolve)
    {
        if (!visited.Add(node))
        {
            return;
        }

        switch (node)
        {
            case YamlMappingNode map:
                foreach (var (_, value) in map)
                {
                    WalkValues(value, mappingKeyNodes, visited, resolve);
                }

                break;
            case YamlSequenceNode sequence:
                foreach (var item in sequence)
                {
                    WalkValues(item, mappingKeyNodes, visited, resolve);
                }

                break;
            case YamlScalarNode scalar:
                if (scalar.Value is { } input && Pattern.IsMatch(input))
                {
                    if (mappingKeyNodes.Contains(scalar))
                    {
                        throw new CompositionException(
                            "Environment substitution cannot modify a YAML node " +
                            "shared with a mapping key.");
                    }

                    scalar.Value = Substitute(input, resolve);
                }

                break;
        }
    }

    private static string Substitute(string input, Func<string, string?> resolve)
    {
        return Pattern.Replace(input, match =>
        {
            var value = resolve(match.Groups["name"].Value);
            if (value is not null)
            {
                return value;
            }

            if (match.Groups["fallback"].Success)
            {
                return match.Groups["fallback"].Value;
            }

            throw new CompositionException(
                $"Environment variable '{match.Groups["name"].Value}' is not set and no default is given.");
        });
    }
}
