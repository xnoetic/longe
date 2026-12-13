using System.Text;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Cordis.Loader;

/// <summary>Whether a collected composition row mounts.</summary>
public enum CollectedRowState
{
    /// <summary><c>disabled</c> absent or literal <see langword="false"/>.</summary>
    Enabled,

    /// <summary><c>disabled: true</c>.</summary>
    Disabled,

    /// <summary><c>disabled</c> holds a <c>${ENV}</c> marker or another non-literal value —
    /// evaluated only at real load time (upstream <c>isJsExpr(disabled)</c>).</summary>
    Lazy,

    /// <summary>The row failed structural parsing; <see cref="CollectedRow.Fault"/> holds why.</summary>
    Faulted,
}

/// <summary>
/// One composed composition row observed without environment substitution, config binding,
/// or plugin construction — the rows a load would consider, in application order.
/// </summary>
/// <param name="Id">Literal row id, or <see langword="null"/> when the row lacks a usable one.</param>
/// <param name="Name">Literal plugin name, or <see langword="null"/> when missing/non-literal.</param>
/// <param name="State">Mount disposition of the row.</param>
/// <param name="Source">Diagnostic source of the document or patch that last touched the row.</param>
/// <param name="Fault">Structural parse failure for <see cref="CollectedRowState.Faulted"/> rows.</param>
/// <param name="Config">
/// The row's raw <c>config</c> mapping converted to JSON with literals intact —
/// <c>${ENV}</c> markers remain literal strings, never substituted during collection.
/// <see langword="null"/> when the row (or its last touching patch) declares no config.
/// </param>
public sealed record CollectedRow(
    string? Id,
    string? Name,
    CollectedRowState State,
    string Source,
    string? Fault,
    JsonNode? Config = null);

/// <summary>A non-fatal collection finding carried by <see cref="RowCollection"/>.</summary>
/// <param name="Level"><c>"error"</c> or <c>"warning"</c>.</param>
/// <param name="Message">The finding text.</param>
public sealed record CollectDiagnostic(string Level, string Message);

/// <summary>
/// The composed row list plus every non-fatal finding collection produced. Caller-visible
/// structural failures that abort a whole document instead surface as thrown
/// <see cref="CompositionException"/>s, matching the render path.
/// </summary>
/// <param name="Rows">Composed rows in application order, including disabled and faulted rows.</param>
/// <param name="Diagnostics">Warnings and errors recorded while composing.</param>
public sealed record RowCollection(
    IReadOnlyList<CollectedRow> Rows,
    IReadOnlyList<CollectDiagnostic> Diagnostics);

public sealed partial class CompositionLoader
{
    /// <summary>
    /// Composes a file composition into a row list without environment substitution, config
    /// binding, or plugin construction — the collection-half of a schema dump
    /// (<c>--dump-config-schema</c>; upstream <c>collectConfigSchemas</c> entry walk). Rows
    /// that fail structural parsing are kept as <see cref="CollectedRowState.Faulted"/> rows
    /// instead of aborting the collection, so downstream tooling can still list their
    /// siblings. Unlike upstream, <c>include</c> files here are document-level (not plugin
    /// rows): a broken include becomes an <c>"error"</c> diagnostic and its rows are absent,
    /// while the other files still contribute.
    /// </summary>
    /// <param name="path">The root YAML composition path.</param>
    /// <param name="patchLayers">Ordered patch YAML and its diagnostic source.</param>
    /// <returns>The composed rows and the diagnostics produced while composing them.</returns>
    public async ValueTask<RowCollection> CollectFileAsync(
        string path,
        IReadOnlyList<CompositionPatchLayer> patchLayers)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(patchLayers);

        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new CompositionException($"Composition file '{fullPath}' does not exist.");
        }

        var builder = new CollectBuilder();
        await CollectFileAsync(builder, fullPath, new HashSet<string>(StringComparer.Ordinal))
            .ConfigureAwait(false);
        CollectCallerPatchLayers(builder, patchLayers);
        return builder.Collect();
    }

    /// <summary>Collects an inline composition; <c>include</c> is rejected as in the render path.</summary>
    /// <param name="yaml">The root YAML composition.</param>
    /// <param name="patchLayers">Ordered patch layers applied last.</param>
    /// <param name="source">Optional diagnostic label for the inline document.</param>
    public RowCollection Collect(
        string yaml,
        IReadOnlyList<CompositionPatchLayer> patchLayers,
        string? source = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(yaml);
        ArgumentNullException.ThrowIfNull(patchLayers);

        var sourceLabel = source ?? "<inline>";
        var builder = new CollectBuilder();
        using var reader = new StringReader(yaml);
        var root = ParseDocument(reader, sourceLabel);
        ValidateTopLevelKeys(root, sourceLabel, "include", "plugins", "patches");
        RejectInclude(root, sourceLabel);
        CollectDocument(builder, root, sourceLabel);
        CollectCallerPatchLayers(builder, patchLayers);
        return builder.Collect();
    }

    private async ValueTask CollectFileAsync(
        CollectBuilder builder,
        string fullPath,
        ISet<string> visiting)
    {
        if (!visiting.Add(fullPath))
        {
            builder.Error($"Include cycle detected at '{fullPath}'.");
            return;
        }

        try
        {
            string yaml;
            try
            {
                var bytes = await File.ReadAllBytesAsync(fullPath).ConfigureAwait(false);
                yaml = DecodeStrictUtf8(bytes);
            }
            catch (Exception failure) when (failure is IOException
                or UnauthorizedAccessException
                or DecoderFallbackException)
            {
                builder.Error(
                    $"Cannot read UTF-8 composition file '{fullPath}': {failure.Message}");
                return;
            }

            YamlMappingNode root;
            try
            {
                using var reader = new StringReader(yaml);
                root = ParseDocument(reader, fullPath);
                ValidateTopLevelKeys(root, fullPath, "include", "plugins", "patches");
            }
            catch (CompositionException failure)
            {
                builder.Error(failure.Message);
                return;
            }

            if (TryGetChild(root, "include", out var includeNode))
            {
                if (includeNode is not YamlSequenceNode includes)
                {
                    builder.Error($"'{fullPath}': 'include' must be a sequence of file paths.");
                    return;
                }

                var directory = Path.GetDirectoryName(fullPath)!;
                foreach (var item in includes)
                {
                    if (!TryGetStringValue(item, out var relative) || relative.Length == 0)
                    {
                        builder.Error($"Every 'include' entry must be a non-empty string (at {fullPath}).");
                        continue;
                    }

                    var includePath = Path.GetFullPath(Path.Combine(directory, relative));
                    if (!File.Exists(includePath))
                    {
                        builder.Error($"'{fullPath}': included file '{includePath}' does not exist.");
                        continue;
                    }

                    await CollectFileAsync(builder, includePath, visiting).ConfigureAwait(false);
                }
            }

            CollectDocument(builder, root, fullPath);
        }
        finally
        {
            visiting.Remove(fullPath);
        }
    }

    private static void CollectDocument(
        CollectBuilder builder,
        YamlMappingNode root,
        string source)
    {
        if (TryGetChild(root, "plugins", out var pluginsNode))
        {
            CollectRows(builder, pluginsNode, source, "plugins");
        }

        if (TryGetChild(root, "patches", out var patchesNode))
        {
            CollectPatches(builder, patchesNode, source);
        }
    }

    private void CollectCallerPatchLayers(
        CollectBuilder builder,
        IReadOnlyList<CompositionPatchLayer> patchLayers)
    {
        for (var index = 0; index < patchLayers.Count; index++)
        {
            var source = patchLayers[index].Source;
            var yaml = patchLayers[index].Yaml;
            if (string.IsNullOrWhiteSpace(yaml))
            {
                builder.Error($"'{source}' contains no YAML patch layer.");
                continue;
            }

            YamlNode node;
            try
            {
                using var reader = new StringReader(yaml);
                node = ParseNode(reader, source);
            }
            catch (CompositionException failure)
            {
                builder.Error(failure.Message);
                continue;
            }

            if (node is YamlMappingNode mapping)
            {
                try
                {
                    ValidateTopLevelKeys(mapping, source, "patches");
                }
                catch (CompositionException failure)
                {
                    builder.Error(failure.Message);
                    continue;
                }

                if (!TryGetChild(mapping, "patches", out var patchesNode))
                {
                    builder.Error($"'{source}' requires a 'patches' sequence.");
                    continue;
                }

                CollectPatches(builder, patchesNode, source);
                continue;
            }

            CollectPatches(builder, node, source);
        }
    }

    private static void CollectPatches(
        CollectBuilder builder,
        YamlNode patchesNode,
        string source)
    {
        if (patchesNode is not YamlSequenceNode patches)
        {
            builder.Error($"'{source}': 'patches' must be a sequence of mappings.");
            return;
        }

        foreach (var item in patches)
        {
            if (item is not YamlMappingNode patch)
            {
                builder.Error($"'{source}': every patch must be a mapping.");
                continue;
            }

            CollectPatch(builder, patch, source);
        }
    }

    private static void CollectPatch(
        CollectBuilder builder,
        YamlMappingNode patch,
        string source)
    {
        string? id = null;
        string? expectedName = null;
        string? replacementName = null;
        var hasDisabled = false;
        var disabled = CollectedRowState.Enabled;
        var hasConfig = false;
        YamlNode? configNode = null;
        YamlNode? insert = null;
        var failed = false;
        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (keyNode, value) in patch)
        {
            var location = $"patch in '{source}'";
            string key;
            try
            {
                key = UniqueStructuralKey(keyNode, location, keys);
            }
            catch (CompositionException failure)
            {
                builder.Error(failure.Message);
                return;
            }

            try
            {
                switch (key)
                {
                    case "id":
                        id = RequiredString(value, "Patch 'id'", source);
                        break;
                    case "name":
                        expectedName = RequiredString(value, "Patch 'name'", source);
                        break;
                    case "replaceName":
                        replacementName = RequiredString(value, "Patch 'replaceName'", source);
                        break;
                    case "disabled":
                        hasDisabled = true;
                        disabled = CollectState(value, $"Patch 'disabled'", source);
                        break;
                    case "config":
                        hasConfig = true;
                        configNode = value;
                        break;
                    case "insert":
                        insert = value;
                        break;
                    default:
                        throw new CompositionException(
                            $"Unexpected patch key '{key}' (at {source}); allowed: id, name, replaceName, disabled, config, insert.");
                }
            }
            catch (CompositionException failure)
            {
                // 补丁字段结构错误否决整份补丁（渲染路径同款），但收集继续处理后续补丁。
                builder.Error(failure.Message);
                failed = true;
            }
        }

        if (failed)
        {
            return;
        }

        if (insert is not null)
        {
            if (id is not null || expectedName is not null || replacementName is not null || hasDisabled || hasConfig)
            {
                builder.Error(
                    $"'{source}': a top-level 'insert' patch cannot also target or override a row.");
                return;
            }

            CollectRows(builder, insert, source, "insert");
            return;
        }

        if (id is null)
        {
            builder.Error($"'{source}': a non-insert patch requires an 'id'.");
            return;
        }

        builder.Override(id, expectedName, replacementName, hasDisabled, disabled, hasConfig,
            configNode is null ? null : ToJson(configNode), source);
    }

    private static void CollectRows(
        CollectBuilder builder,
        YamlNode rowsNode,
        string source,
        string field)
    {
        if (rowsNode is not YamlSequenceNode rows)
        {
            builder.Error($"'{source}': '{field}' must be a sequence of mappings.");
            return;
        }

        foreach (var item in rows)
        {
            if (item is not YamlMappingNode entry)
            {
                builder.Append(new CollectedRow(
                    null, null, CollectedRowState.Faulted, source,
                    $"Every '{field}' entry must be a mapping (at {source})."));
                continue;
            }

            string? id = null;
            string? name = null;
            var state = CollectedRowState.Enabled;
            YamlNode? configNode = null;
            var faults = new List<string>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (keyNode, value) in entry)
            {
                var location = $"'{field}' entry in '{source}'";
                string key;
                try
                {
                    key = UniqueStructuralKey(keyNode, location, keys);
                }
                catch (CompositionException failure)
                {
                    faults.Add(failure.Message);
                    continue;
                }

                try
                {
                    switch (key)
                    {
                        case "id":
                            id = RequiredString(value, $"'{field}' entry 'id'", source);
                            break;
                        case "name":
                            name = RequiredString(value, $"'{field}' entry 'name'", source);
                            break;
                        case "disabled":
                            state = CollectState(value, $"Row '{id ?? "?"}' 'disabled'", source);
                            break;
                        case "config":
                            configNode = value;
                            break;
                        default:
                            faults.Add(
                                $"Unexpected key '{key}' in row '{id ?? "?"}' (at {source}); " +
                                "allowed: id, name, disabled, config.");
                            break;
                    }
                }
                catch (CompositionException failure)
                {
                    faults.Add(failure.Message);
                }
            }

            if (id is null)
            {
                faults.Add($"Every '{field}' entry requires a stable non-empty 'id' (at {source}).");
            }

            if (name is null)
            {
                faults.Add($"Row '{id ?? "?"}' requires a non-empty 'name' (at {source}).");
            }

            builder.Append(new CollectedRow(
                id,
                name,
                faults.Count > 0 ? CollectedRowState.Faulted : state,
                source,
                faults.Count > 0 ? string.Join(" ", faults) : null,
                configNode is null ? null : ToJson(configNode)));
        }
    }

    /// <summary>
    /// <c>disabled</c> is the only lazy field whose collection-time disposition matters:
    /// a <c>${ENV}</c> marker (or any other non-boolean literal) keeps the row dormant at
    /// collection time without evaluating it — evaluated only when a real load binds it.
    /// </summary>
    private static CollectedRowState CollectState(YamlNode node, string field, string source)
    {
        if (node is YamlScalarNode scalar
            && scalar.Value is { } text
            && text.Contains("${", StringComparison.Ordinal))
        {
            return CollectedRowState.Lazy;
        }

        return RequiredBoolean(node, field, source)
            ? CollectedRowState.Disabled
            : CollectedRowState.Enabled;
    }

    /// <summary>
    /// Converts a raw YAML subtree to JSON nodes without evaluating anything: scalars type
    /// by plain-style inference (bool/int/float/null, else string — the same inference a
    /// real binding would start from), and <c>${ENV}</c> text stays literal.
    /// </summary>
    private static JsonNode? ToJson(YamlNode node)
    {
        switch (node)
        {
            case YamlScalarNode scalar:
                {
                    var text = scalar.Value ?? string.Empty;
                    if (scalar.Style == ScalarStyle.Plain)
                    {
                        if (text is "~" or "null" or "Null" or "NULL" or "")
                        {
                            return null;
                        }

                        if (text is "true" or "True" or "TRUE")
                        {
                            return JsonValue.Create(true);
                        }

                        if (text is "false" or "False" or "FALSE")
                        {
                            return JsonValue.Create(false);
                        }

                        if (long.TryParse(
                            text,
                            System.Globalization.NumberStyles.Integer,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var integer))
                        {
                            return JsonValue.Create(integer);
                        }

                        if (double.TryParse(
                            text,
                            System.Globalization.NumberStyles.Float | System.Globalization.NumberStyles.AllowThousands,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var floating)
                            && !double.IsNaN(floating) && !double.IsInfinity(floating))
                        {
                            return JsonValue.Create(floating);
                        }
                    }

                    return JsonValue.Create(text);
                }
            case YamlSequenceNode sequence:
                return new JsonArray(sequence.Select(child => ToJson(child)).ToArray());
            case YamlMappingNode mapping:
                {
                    var result = new JsonObject();
                    foreach (var (keyNode, value) in mapping)
                    {
                        var key = keyNode is YamlScalarNode keyScalar
                            ? keyScalar.Value ?? string.Empty
                            : ToJson(keyNode)?.ToJsonString() ?? string.Empty;
                        result[key] = ToJson(value);
                    }

                    return result;
                }
            default:
                return null;
        }
    }

    /// <summary>
    /// The tolerant counterpart of <c>CompositionBuilder</c>: patch targeting failures
    /// become warning diagnostics instead of aborting the collection (upstream warns and
    /// skips), and a duplicated row id makes the id untargetable without removing either row
    /// from the listing (upstream de-indexes the target on redeclare).
    /// </summary>
    private sealed class CollectBuilder
    {
        private readonly List<CollectedRow> _rows = [];
        private readonly Dictionary<string, int> _byId = new(StringComparer.Ordinal);
        private readonly HashSet<string> _untargetable = new(StringComparer.Ordinal);
        private readonly List<CollectDiagnostic> _diagnostics = [];

        public void Error(string message) => _diagnostics.Add(new CollectDiagnostic("error", message));

        public void Warn(string message) => _diagnostics.Add(new CollectDiagnostic("warning", message));

        public void Append(CollectedRow row)
        {
            _rows.Add(row);
            if (row.Id is null)
            {
                return;
            }

            if (!_byId.TryAdd(row.Id, _rows.Count - 1))
            {
                _byId.Remove(row.Id);
                _untargetable.Add(row.Id);
                Error($"Duplicate composition row id '{row.Id}' (at {row.Source}); " +
                    "later patches cannot target a redeclared id.");
            }
        }

        public void Override(
            string id,
            string? expectedName,
            string? replacementName,
            bool hasDisabled,
            CollectedRowState disabled,
            bool hasConfig,
            JsonNode? config,
            string source)
        {
            if (!_byId.TryGetValue(id, out var index))
            {
                Warn($"Patch target row '{id}' does not exist when '{source}' is applied; patch skipped.");
                return;
            }

            var row = _rows[index];
            if (expectedName is not null && expectedName != row.Name)
            {
                Warn($"Patch name mismatch for row '{id}' (expected '{row.Name}', got " +
                    $"'{expectedName}' at {source}); patch skipped.");
                return;
            }

            var name = replacementName ?? row.Name;
            var state = hasDisabled ? disabled : row.State;
            var touched = replacementName is not null || hasDisabled || hasConfig;
            _rows[index] = row with
            {
                Name = name,
                State = state,
                Source = touched ? source : row.Source,
                // config 按补丁整体替换（上游 replace, not deep-merge 同款语义）。
                Config = hasConfig ? config : row.Config,
            };
        }

        public RowCollection Collect() => new(_rows, _diagnostics);
    }
}
