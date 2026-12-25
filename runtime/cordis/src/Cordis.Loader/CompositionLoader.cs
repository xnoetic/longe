using System.ComponentModel.DataAnnotations;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Cordis.Loader;

/// <summary>
/// Resolves YAML composition documents into stable-id rows and mounts the
/// resulting candidate through <see cref="MountedComposition"/>.
/// <para>
/// Includes are expanded depth-first. Each document appends its <c>plugins</c>
/// rows and then applies its ordered <c>patches</c>. Caller patch layers run
/// last in argument order. A target patch keeps its row in place and replaces
/// the complete <c>config</c> subtree; an <c>insert</c> patch appends rows.
/// </para>
/// </summary>
public sealed partial class CompositionLoader
{
    private const string StringTag = "tag:yaml.org,2002:str";
    private const string BooleanTag = "tag:yaml.org,2002:bool";
    private const string IntegerTag = "tag:yaml.org,2002:int";
    private const string FloatTag = "tag:yaml.org,2002:float";
    private const string NullTag = "tag:yaml.org,2002:null";
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private readonly PluginCatalog _catalog;
    private readonly bool _bestEffortStartup;
    private readonly Func<string, string?> _environment;
    private readonly Action<string>? _warn;
    private readonly Func<string, bool>? _skipMissingEnablePatchTarget;

    /// <summary>Creates a loader resolving plugin names through <paramref name="catalog"/>.</summary>
    /// <param name="catalog">The catalog used to resolve every final row.</param>
    public CompositionLoader(PluginCatalog catalog)
        : this(catalog, Environment.GetEnvironmentVariable)
    {
    }

    /// <summary>Creates a loader using an explicit environment resolver.</summary>
    /// <param name="catalog">The catalog used to resolve every final row.</param>
    /// <param name="environment">Returns a substitution value, or <see langword="null"/> when unset.</param>
    /// <param name="bestEffortStartup">初次挂载保留行级失败，交由宿主启动审计裁决。</param>
    /// <param name="warn">警告接收委托；若为 null 则写向 stderr。</param>
    /// <param name="skipMissingEnablePatchTarget">
    /// Identifies retired rows whose legacy enable-only patches should be skipped.
    /// </param>
    public CompositionLoader(
        PluginCatalog catalog,
        Func<string, string?> environment,
        bool bestEffortStartup = false,
        Action<string>? warn = null,
        Func<string, bool>? skipMissingEnablePatchTarget = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(environment);
        _catalog = catalog;
        _environment = environment;
        _bestEffortStartup = bestEffortStartup;
        _warn = warn;
        _skipMissingEnablePatchTarget = skipMissingEnablePatchTarget;
    }

    /// <summary>
    /// Renders a file composition without mounting it. Include paths are
    /// resolved relative to each including file, and every file is decoded as
    /// strict UTF-8.
    /// </summary>
    /// <param name="path">The root YAML composition path.</param>
    /// <param name="patchLayers">
    /// Ordered YAML patch layers. Each layer is either a <c>patches</c> mapping
    /// or a patch sequence and cannot contribute base rows or includes.
    /// </param>
    /// <returns>An immutable, validated composition candidate.</returns>
    public async ValueTask<RenderedComposition> RenderFileAsync(
        string path,
        params string[] patchLayers)
        => await RenderFileAsync(path, LabelPatchLayers(patchLayers)).ConfigureAwait(false);

    /// <summary>
    /// Renders a file composition with ordered source-aware caller patches.
    /// Include paths are resolved relative to each including file.
    /// </summary>
    /// <param name="path">The root YAML composition path.</param>
    /// <param name="patchLayers">Ordered patch YAML and its diagnostic source.</param>
    /// <returns>An immutable, validated composition candidate.</returns>
    public async ValueTask<RenderedComposition> RenderFileAsync(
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

        var builder = new CompositionBuilder(_warn, _skipMissingEnablePatchTarget);
        await ApplyFileAsync(builder, fullPath, new HashSet<string>(StringComparer.Ordinal));
        ApplyCallerPatchLayers(builder, patchLayers);
        return Prepare(builder.Rows, fullPath);
    }

    /// <summary>Renders an inline composition without mounting it.</summary>
    /// <param name="yaml">The root YAML composition.</param>
    /// <param name="patchLayers">
    /// Ordered YAML patch layers. Each layer is either a <c>patches</c> mapping
    /// or a patch sequence and cannot contribute base rows or includes.
    /// </param>
    /// <returns>An immutable, validated composition candidate.</returns>
    public RenderedComposition Render(string yaml, params string[] patchLayers)
    {
        ArgumentException.ThrowIfNullOrEmpty(yaml);
        ArgumentNullException.ThrowIfNull(patchLayers);
        return RenderInline(yaml, LabelPatchLayers(patchLayers), "<inline>", substituteRoot: true);
    }

    /// <summary>
    /// Renders a candidate from an already rendered composition YAML
    /// (<see cref="RenderedComposition.Yaml"/> / <see cref="CompositionSourceSnapshot.Yaml"/>)
    /// plus fresh caller patch layers. The rendered root is the post-substitution
    /// authoritative form, so environment substitution runs only on the patch
    /// layers: substituting the root again would re-expand <c>${VAR}</c> text that
    /// an environment value or fallback inserted the first time — silently changing
    /// the value, or rejecting the update when the inner variable is unset
    /// (formal/lean/findings/loader-rendered-yaml-resubstitution.md).
    /// </summary>
    /// <param name="renderedYaml">The authoritative rendered composition YAML.</param>
    /// <param name="patchLayers">Ordered YAML patch layers applied last.</param>
    /// <returns>An immutable, validated composition candidate.</returns>
    public RenderedComposition RenderFromRendered(string renderedYaml, params string[] patchLayers)
    {
        ArgumentException.ThrowIfNullOrEmpty(renderedYaml);
        ArgumentNullException.ThrowIfNull(patchLayers);
        return RenderInline(renderedYaml, LabelPatchLayers(patchLayers), "<inline>", substituteRoot: false);
    }

    private RenderedComposition RenderInline(
        string yaml,
        IReadOnlyList<CompositionPatchLayer> patchLayers,
        string sourceLabel,
        bool substituteRoot)
    {
        var builder = new CompositionBuilder(_warn, _skipMissingEnablePatchTarget);
        using var reader = new StringReader(yaml);
        var root = ParseDocument(reader, sourceLabel);
        if (substituteRoot)
        {
            EnvSubstitution.Apply(root, _environment);
        }

        ValidateTopLevelKeys(root, sourceLabel, "include", "plugins", "patches");
        RejectInclude(root, sourceLabel);
        ApplyDocument(builder, root, sourceLabel);
        ApplyCallerPatchLayers(builder, patchLayers);
        return Prepare(builder.Rows, sourceLabel);
    }

    /// <summary>
    /// Renders an inline composition with ordered source-aware caller patches
    /// (same as <see cref="Render(string, string[])"/> but preserving each layer's
    /// diagnostic source — used by the profile <c>bundles:</c> stack so bundle patch
    /// paths surface in row sources and error messages).
    /// </summary>
    /// <param name="yaml">The root YAML composition.</param>
    /// <param name="patchLayers">Ordered patch layers applied last.</param>
    /// <returns>An immutable, validated composition candidate.</returns>
    public RenderedComposition Render(
        string yaml,
        IReadOnlyList<CompositionPatchLayer> patchLayers,
        string? source = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(yaml);
        ArgumentNullException.ThrowIfNull(patchLayers);

        return RenderInline(yaml, patchLayers, source ?? "<inline>", substituteRoot: true);
    }

    /// <summary>
    /// Previews environment substitution for arbitrary YAML text against this
    /// loader's resolver — what the composition/patch author would get if the
    /// same text were rendered right now. Never mutates mounted state.
    /// </summary>
    /// <param name="yaml">The YAML text to preview.</param>
    public EnvSubstitutionPreview PreviewEnvironment(string yaml)
        => EnvSubstitution.Preview(yaml, _environment);

    /// <summary>
    /// Loads and mounts a file composition. The returned owner can replace the
    /// mounted candidate transactionally or dispose all of its rows.
    /// </summary>
    /// <param name="context">The parent context for the composition scope.</param>
    /// <param name="path">The root YAML composition path.</param>
    /// <param name="patchLayers">Ordered caller patch layers applied last.</param>
    /// <returns>The mounted composition owner.</returns>
    public async ValueTask<MountedComposition> LoadFileAsync(
        Context context,
        string path,
        params string[] patchLayers)
        => await LoadFileAsync(context, path, LabelPatchLayers(patchLayers)).ConfigureAwait(false);

    /// <summary>
    /// Loads and mounts a file composition with ordered source-aware caller patches.
    /// </summary>
    /// <param name="context">The parent context for the composition scope.</param>
    /// <param name="path">The root YAML composition path.</param>
    /// <param name="patchLayers">Ordered patch YAML and its diagnostic source.</param>
    /// <returns>The mounted composition owner.</returns>
    public async ValueTask<MountedComposition> LoadFileAsync(
        Context context,
        string path,
        IReadOnlyList<CompositionPatchLayer> patchLayers)
    {
        ArgumentNullException.ThrowIfNull(context);
        var rendered = await RenderFileAsync(path, patchLayers);
        return await MountedComposition.CreateAsync(context, rendered, _bestEffortStartup);
    }

    /// <summary>
    /// Loads and mounts an inline composition. Inline documents cannot use
    /// <c>include</c> because they have no base directory.
    /// </summary>
    /// <param name="context">The parent context for the composition scope.</param>
    /// <param name="yaml">The root YAML composition.</param>
    /// <param name="patchLayers">Ordered caller patch layers applied last.</param>
    /// <returns>The mounted composition owner.</returns>
    public async ValueTask<MountedComposition> LoadAsync(
        Context context,
        string yaml,
        params string[] patchLayers)
    {
        ArgumentNullException.ThrowIfNull(context);
        var rendered = Render(yaml, patchLayers);
        return await MountedComposition.CreateAsync(context, rendered, _bestEffortStartup);
    }

    /// <summary>
    /// Loads and mounts an inline composition with ordered source-aware caller
    /// patches — the <see cref="Render(string, IReadOnlyList{CompositionPatchLayer})"/>
    /// counterpart for mounting.
    /// </summary>
    /// <param name="context">The parent context for the composition scope.</param>
    /// <param name="yaml">The root YAML composition.</param>
    /// <param name="patchLayers">Ordered patch layers applied last.</param>
    /// <returns>The mounted composition owner.</returns>
    public async ValueTask<MountedComposition> LoadAsync(
        Context context,
        string yaml,
        IReadOnlyList<CompositionPatchLayer> patchLayers,
        string? source = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var rendered = Render(yaml, patchLayers, source);
        return await MountedComposition.CreateAsync(context, rendered, _bestEffortStartup);
    }

    private async ValueTask ApplyFileAsync(
        CompositionBuilder builder,
        string fullPath,
        ISet<string> visiting)
    {
        if (!visiting.Add(fullPath))
        {
            throw new CompositionException($"Include cycle detected at '{fullPath}'.");
        }

        try
        {
            string yaml;
            try
            {
                var bytes = await File.ReadAllBytesAsync(fullPath);
                yaml = DecodeStrictUtf8(bytes);
            }
            catch (Exception failure) when (failure is IOException
                or UnauthorizedAccessException
                or DecoderFallbackException)
            {
                throw new CompositionException(
                    $"Cannot read UTF-8 composition file '{fullPath}': {failure.Message}",
                    failure);
            }

            using var reader = new StringReader(yaml);
            var root = ParseDocument(reader, fullPath);
            EnvSubstitution.Apply(root, _environment);
            ValidateTopLevelKeys(root, fullPath, "include", "plugins", "patches");

            if (TryGetChild(root, "include", out var includeNode))
            {
                if (includeNode is not YamlSequenceNode includes)
                {
                    throw new CompositionException(
                        $"'{fullPath}': 'include' must be a sequence of file paths.");
                }

                var directory = Path.GetDirectoryName(fullPath)!;
                foreach (var item in includes)
                {
                    var relative = RequiredString(item, "Every 'include' entry", fullPath);

                    var includePath = Path.GetFullPath(Path.Combine(directory, relative));
                    if (!File.Exists(includePath))
                    {
                        throw new CompositionException(
                            $"'{fullPath}': included file '{includePath}' does not exist.");
                    }

                    await ApplyFileAsync(builder, includePath, visiting);
                }
            }

            ApplyDocument(builder, root, fullPath);
        }
        finally
        {
            visiting.Remove(fullPath);
        }
    }

    private static string DecodeStrictUtf8(byte[] bytes)
    {
        var text = StrictUtf8.GetString(bytes);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    private static void ApplyDocument(
        CompositionBuilder builder,
        YamlMappingNode root,
        string source)
    {
        if (TryGetChild(root, "plugins", out var pluginsNode))
        {
            foreach (var row in ParseRows(pluginsNode, source, "plugins"))
            {
                builder.Append(row);
            }
        }

        if (TryGetChild(root, "patches", out var patchesNode))
        {
            ApplyPatches(builder, patchesNode, source);
        }
    }

    private void ApplyCallerPatchLayers(
        CompositionBuilder builder,
        IReadOnlyList<CompositionPatchLayer> patchLayers)
    {
        for (var index = 0; index < patchLayers.Count; index++)
        {
            var source = patchLayers[index].Source;
            var yaml = patchLayers[index].Yaml;
            if (string.IsNullOrWhiteSpace(yaml))
            {
                throw new CompositionException($"'{source}' contains no YAML patch layer.");
            }

            using var reader = new StringReader(yaml);
            var node = ParseNode(reader, source);
            EnvSubstitution.Apply(node, _environment);
            if (node is YamlMappingNode mapping)
            {
                ValidateTopLevelKeys(mapping, source, "patches");
                if (!TryGetChild(mapping, "patches", out var patchesNode))
                {
                    throw new CompositionException($"'{source}' requires a 'patches' sequence.");
                }

                ApplyPatches(builder, patchesNode, source);
                continue;
            }

            ApplyPatches(builder, node, source);
        }
    }

    private static IReadOnlyList<CompositionPatchLayer> LabelPatchLayers(
        IReadOnlyList<string> patchLayers)
    {
        ArgumentNullException.ThrowIfNull(patchLayers);
        return patchLayers
            .Select((yaml, index) => new CompositionPatchLayer($"<patch:{index + 1}>", yaml))
            .ToArray();
    }

    private static void ApplyPatches(
        CompositionBuilder builder,
        YamlNode patchesNode,
        string source)
    {
        if (patchesNode is not YamlSequenceNode patches)
        {
            throw new CompositionException($"'{source}': 'patches' must be a sequence of mappings.");
        }

        foreach (var item in patches)
        {
            if (item is not YamlMappingNode patch)
            {
                throw new CompositionException($"'{source}': every patch must be a mapping.");
            }

            ApplyPatch(builder, patch, source);
        }
    }

    private static void ApplyPatch(
        CompositionBuilder builder,
        YamlMappingNode patch,
        string source)
    {
        string? id = null;
        string? expectedName = null;
        string? replacementName = null;
        var hasDisabled = false;
        var disabled = false;
        var hasConfig = false;
        YamlNode? config = null;
        YamlNode? insert = null;
        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (keyNode, value) in patch)
        {
            var location = $"patch in '{source}'";
            var key = UniqueStructuralKey(keyNode, location, keys);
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
                    disabled = RequiredBoolean(value, "Patch 'disabled'", source);
                    break;
                case "config":
                    hasConfig = true;
                    config = IsNull(value) ? null : value;
                    break;
                case "insert":
                    insert = value;
                    break;
                default:
                    throw new CompositionException(
                        $"Unexpected patch key '{key}' (at {source}); allowed: id, name, replaceName, disabled, config, insert.");
            }
        }

        if (insert is not null)
        {
            if (id is not null || expectedName is not null || replacementName is not null || hasDisabled || hasConfig)
            {
                throw new CompositionException(
                    $"'{source}': a top-level 'insert' patch cannot also target or override a row.");
            }

            foreach (var row in ParseRows(insert, source, "insert"))
            {
                builder.Append(row);
            }

            return;
        }

        if (id is null)
        {
            throw new CompositionException($"'{source}': a non-insert patch requires an 'id'.");
        }

        builder.Override(id, expectedName, replacementName, hasDisabled, disabled, hasConfig, config, source);
    }

    private static IReadOnlyList<MutableRow> ParseRows(
        YamlNode rowsNode,
        string source,
        string field)
    {
        if (rowsNode is not YamlSequenceNode rows)
        {
            throw new CompositionException($"'{source}': '{field}' must be a sequence of mappings.");
        }

        var result = new List<MutableRow>(rows.Children.Count);
        foreach (var item in rows)
        {
            if (item is not YamlMappingNode entry)
            {
                throw new CompositionException(
                    $"'{source}:{item.Start.Line}:{item.Start.Column}': every '{field}' entry must be a mapping.");
            }

            string? id = null;
            string? name = null;
            var disabled = false;
            YamlNode? config = null;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (keyNode, value) in entry)
            {
                var location = $"'{field}' entry in '{source}'";
                var key = UniqueStructuralKey(keyNode, location, keys);
                switch (key)
                {
                    case "id":
                        id = RequiredString(value, $"'{field}' entry 'id'", source);
                        break;
                    case "name":
                        name = RequiredString(value, $"'{field}' entry 'name'", source);
                        break;
                    case "disabled":
                        disabled = RequiredBoolean(value, $"Row '{id ?? "?"}' 'disabled'", source);
                        break;
                    case "config":
                        config = IsNull(value) ? null : value;
                        break;
                    default:
                        throw new CompositionException(
                            $"Unexpected key '{key}' in row '{id ?? "?"}' (at {source}); " +
                            "allowed: id, name, disabled, config.");
                }
            }

            if (id is null)
            {
                throw new CompositionException(
                    $"Every '{field}' entry requires a stable non-empty 'id' (at {source}).");
            }

            if (name is null)
            {
                throw new CompositionException(
                    $"Row '{id}' requires a non-empty 'name' (at {source}).");
            }

            result.Add(new MutableRow(id, name, disabled, config, source));
        }

        return result;
    }

    private RenderedComposition Prepare(IReadOnlyList<MutableRow> rows, string source)
    {
        var prepared = new PreparedPluginRow[rows.Count];
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            string? configYaml;
            try
            {
                configYaml = row.Config is null
                    ? null
                    : SerializeNode(NormalizeConfigNode(row.Config, row.Id, row.Source));
            }
            catch (Exception failure) when (_bestEffortStartup)
            {
                prepared[index] = RenderFailureRow(row, configYaml: null, failure);
                continue;
            }

            if (row.Disabled)
            {
                // 禁用行不解析 catalog（其 name 可能未注册），来源无法判定，记为内建。
                var disabledSpec = new PluginSpec(
                    row.Id, row.Name, row.Disabled, configYaml, row.Source, PluginCatalogSource.Builtin);
                prepared[index] = new PreparedPluginRow(
                    disabledSpec,
                    () => throw new InvalidOperationException(
                        $"Disabled composition row '{row.Id}' cannot create a plugin candidate."),
                    registration: null,
                    configType: null,
                    configValue: null);
                continue;
            }

            try
            {
                var resolved = _catalog.TryResolve(row.Name)
                    ?? throw new CompositionException(
                        $"Unknown plugin '{row.Name}' for row '{row.Id}' (at {row.Source}); known plugins: " +
                        _catalog.DescribeKnownPlugins() + ".");
                var (configType, factory, catalogSource, registration, package) = resolved;
                var spec = new PluginSpec(row.Id, row.Name, row.Disabled, configYaml, row.Source, catalogSource, package);

                object? CreateConfig() => BindConfig(row.Id, row.Name, row.Source, configYaml, configType);

                var validatedConfig = CreateConfig();
                prepared[index] = new PreparedPluginRow(
                    spec,
                    () =>
                    {
                        var config = CreateConfig();
                        return (factory(config), config);
                    },
                    registration,
                    configType,
                    validatedConfig,
                    package);
            }
            catch (Exception failure) when (_bestEffortStartup)
            {
                // 行级 render 失败不否决整份组合（上游 module import 失败同理）：
                // 挂载把它记为无 fiber 的 mount failure，由启动审计裁决。
                prepared[index] = RenderFailureRow(row, configYaml, failure);
            }
        }

        return new RenderedComposition(source, _catalog, prepared, RenderYaml(prepared));
    }

    private static PreparedPluginRow RenderFailureRow(MutableRow row, string? configYaml, Exception failure)
        => new(
            new PluginSpec(
                row.Id, row.Name, row.Disabled, configYaml, row.Source, PluginCatalogSource.Builtin),
            () => throw failure,
            registration: null,
            configType: null,
            configValue: null,
            package: null);

    private static object? BindConfig(
        string id,
        string name,
        string source,
        string? configYaml,
        Type? configType)
    {
        if (configType is null)
        {
            if (configYaml is not null)
            {
                throw new CompositionException(
                    $"Plugin '{name}' in row '{id}' accepts no config (at {source}).");
            }

            return null;
        }

        object instance;
        if (configYaml is null)
        {
            try
            {
                instance = ConfigBinder.CreateDefault(configType);
            }
            catch (MissingMethodException ex)
            {
                throw new CompositionException(
                    $"Plugin '{name}' in row '{id}' declares {configType.Name} without a " +
                    "parameterless constructor and no config was given.", ex);
            }
        }
        else
        {
            try
            {
                instance = ConfigBinder.BindYaml(configYaml, configType)
                    ?? ConfigBinder.CreateDefault(configType);
            }
            catch (YamlException ex)
            {
                throw new CompositionException(
                    $"Config of plugin '{name}' in row '{id}' does not bind to " +
                    $"{configType.Name}: {ex.Message}", ex);
            }
        }

        // 上游 .volatile() 的输出总是引用（缺省字段也得到 VolatileRef<undefined>）；
        // 在校验前补齐声明但缺省的 volatile 引用。
        VolatileConfig.Materialize(instance, VolatileConfig.PathsFor(configType));

        var results = new List<ValidationResult>();
        if (!ValidateConfig(instance, results))
        {
            var details = string.Join(
                Environment.NewLine,
                results.Select(result =>
                    $"  - {string.Join(", ", result.MemberNames)}: {result.ErrorMessage}"));
            throw new CompositionException(
                $"Invalid config for plugin '{name}' in row '{id}':{Environment.NewLine}{details}");
        }

        return instance;
    }

    private static bool ValidateConfig(object instance, List<ValidationResult> results)
        => ConfigValidation.Validate(instance, results);

    private static string RenderYaml(IReadOnlyList<PreparedPluginRow> rows)
    {
        var plugins = new YamlSequenceNode();
        foreach (var row in rows)
        {
            var entry = new YamlMappingNode
            {
                { "id", row.Spec.Id },
                { "name", row.Spec.Name },
            };
            if (row.Spec.Disabled)
            {
                entry.Add("disabled", "true");
            }

            if (row.Spec.ConfigYaml is not null)
            {
                using var reader = new StringReader(row.Spec.ConfigYaml);
                entry.Add("config", ParseNode(reader, $"config for row '{row.Spec.Id}'"));
            }

            plugins.Add(entry);
        }

        var root = new YamlMappingNode { { "plugins", plugins } };
        return SerializeNode(root);
    }

    private static string SerializeNode(YamlNode node)
    {
        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(node)).Save(writer, assignAnchors: false);
        var yaml = writer.ToString().ReplaceLineEndings("\n");
        if (yaml.EndsWith("...\n", StringComparison.Ordinal))
        {
            yaml = yaml[..^4];
        }

        return yaml.TrimEnd('\n') + "\n";
    }

    private static YamlNode NormalizeConfigNode(YamlNode node, string rowId, string source)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                {
                    var stringKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var canonicalKeys = new HashSet<string>(StringComparer.Ordinal);
                    var entries = new List<(YamlNode Key, YamlNode Value, string SortKey)>(
                        mapping.Children.Count);
                    foreach (var (key, value) in mapping)
                    {
                        if (TryGetStringValue(key, out var stringKey)
                            && !stringKeys.Add(stringKey))
                        {
                            throw new CompositionException(
                                $"Config of row '{rowId}' contains duplicate key '{stringKey}' " +
                                $"under case-insensitive matching (at {source}).");
                        }

                        var normalizedKey = NormalizeConfigNode(key, rowId, source);
                        var sortKey = SerializeNode(normalizedKey);
                        if (!canonicalKeys.Add(sortKey))
                        {
                            throw new CompositionException(
                                $"Config of row '{rowId}' contains semantically duplicate mapping keys " +
                                $"(at {source}).");
                        }

                        entries.Add((
                            normalizedKey,
                            NormalizeConfigNode(value, rowId, source),
                            sortKey));
                    }

                    var normalized = new YamlMappingNode();
                    foreach (var (key, value, _) in entries.OrderBy(
                        entry => entry.SortKey,
                        StringComparer.Ordinal))
                    {
                        normalized.Add(key, value);
                    }

                    return normalized;
                }
            case YamlSequenceNode sequence:
                return new YamlSequenceNode(
                    sequence.Select(item => NormalizeConfigNode(item, rowId, source)));
            case YamlScalarNode scalar:
                return NormalizeScalar(scalar);
            default:
                return node;
        }
    }

    private static YamlScalarNode NormalizeScalar(YamlScalarNode scalar)
    {
        var value = scalar.Value ?? string.Empty;
        if (HasTag(scalar, StringTag))
        {
            return new YamlScalarNode(value)
            {
                Tag = scalar.Tag,
                Style = ScalarStyle.Any,
            };
        }

        if (IsNonSpecificString(scalar))
        {
            return CreateStringScalar(value);
        }

        if (HasTag(scalar, NullTag) && IsNullToken(value))
        {
            return CreatePlainScalar("null");
        }

        if (HasTag(scalar, BooleanTag) && bool.TryParse(value, out var taggedBoolean))
        {
            return CreatePlainScalar(taggedBoolean ? "true" : "false");
        }

        if ((HasTag(scalar, IntegerTag) || HasTag(scalar, FloatTag))
            && IsNumberToken(value))
        {
            return CreatePlainScalar(value);
        }

        if (!HasExplicitTag(scalar))
        {
            if (IsQuotedString(scalar))
            {
                return CreateStringScalar(value);
            }

            if (IsNullToken(value))
            {
                return CreatePlainScalar("null");
            }

            if (bool.TryParse(value, out var boolean))
            {
                return CreatePlainScalar(boolean ? "true" : "false");
            }

            if (IsNumberToken(value))
            {
                return CreatePlainScalar(value);
            }

            return CreateStringScalar(value);
        }

        return new YamlScalarNode(value)
        {
            Tag = scalar.Tag,
            Style = ScalarStyle.Any,
        };
    }

    private static YamlScalarNode CreateStringScalar(string value)
        => new(value)
        {
            Style = IsImplicitNonString(value) ? ScalarStyle.DoubleQuoted : ScalarStyle.Any,
        };

    private static YamlScalarNode CreatePlainScalar(string value)
        => new(value) { Style = ScalarStyle.Plain };

    private static YamlMappingNode ParseDocument(TextReader reader, string source)
    {
        var node = ParseNode(reader, source);
        if (node is not YamlMappingNode root)
        {
            throw new CompositionException($"'{source}': the top level must be a mapping.");
        }

        return root;
    }

    private static YamlNode ParseNode(TextReader reader, string source)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(reader);
        }
        catch (YamlException ex)
        {
            throw new CompositionException($"Invalid YAML in '{source}:{ex.Start.Line}:{ex.Start.Column}': {ex.Message}", ex);
        }

        if (stream.Documents.Count == 0)
        {
            throw new CompositionException($"'{source}' contains no YAML document.");
        }

        if (stream.Documents.Count > 1)
        {
            throw new CompositionException(
                $"'{source}' contains multiple YAML documents; exactly one is expected.");
        }

        return stream.Documents[0].RootNode;
    }

    private static void ValidateTopLevelKeys(
        YamlMappingNode root,
        string source,
        params string[] allowed)
    {
        var allowedSet = allowed.ToHashSet(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (keyNode, _) in root)
        {
            var location = $"top level of '{source}'";
            var key = UniqueStructuralKey(keyNode, location, keys);
            if (!allowedSet.Contains(key))
            {
                throw new CompositionException($"Unexpected top-level key '{key}' (at {source}).");
            }
        }
    }

    private static string UniqueStructuralKey(
        YamlNode node,
        string location,
        ISet<string> keys)
    {
        var key = ScalarKey(node, location);
        if (!keys.Add(key))
        {
            throw new CompositionException($"Duplicate key '{key}' at {location}.");
        }

        return key;
    }

    private static string ScalarKey(YamlNode node, string location)
        => node is YamlScalarNode { Value: { Length: > 0 } key } scalar
            && IsStringScalar(scalar)
            ? key
            : throw new CompositionException($"Every mapping key at {location} must be a non-empty string.");

    private static string RequiredString(YamlNode node, string field, string source)
        => node is YamlScalarNode { Value: { Length: > 0 } value } scalar
            && IsStringScalar(scalar)
            ? value
            : throw new CompositionException($"{field} must be a non-empty string (at {source}:{node.Start.Line}:{node.Start.Column}).");

    private static bool RequiredBoolean(YamlNode node, string field, string source)
    {
        if (node is YamlScalarNode scalar
            && (HasTag(scalar, BooleanTag) || (!HasExplicitTag(scalar) && !IsQuotedString(scalar)))
            && bool.TryParse(scalar.Value, out var value))
        {
            return value;
        }

        throw new CompositionException($"{field} must be true or false (at {source}:{node.Start.Line}:{node.Start.Column}).");
    }

    private static bool IsNull(YamlNode node)
        => node is YamlScalarNode scalar
            && IsNull(scalar);

    private static bool IsNull(YamlScalarNode scalar)
        => (HasTag(scalar, NullTag)
                || (!HasExplicitTag(scalar) && !IsQuotedString(scalar)))
            && IsNullToken(scalar.Value);

    private static bool IsStringScalar(YamlScalarNode scalar)
    {
        if (HasTag(scalar, StringTag) || IsNonSpecificString(scalar))
        {
            return true;
        }

        if (HasExplicitTag(scalar))
        {
            return false;
        }

        if (IsQuotedString(scalar))
        {
            return true;
        }

        return !IsImplicitNonString(scalar.Value);
    }

    private static bool TryGetStringValue(YamlNode node, out string value)
    {
        if (node is YamlScalarNode scalar && IsStringScalar(scalar))
        {
            value = scalar.Value ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool IsImplicitNonString(string? value)
        => IsNullToken(value) || bool.TryParse(value, out _) || IsNumberToken(value);

    private static bool IsNumberToken(string? value)
        => double.TryParse(
            value,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out _);

    private static bool IsNullToken(string? value)
        => value is null
            || value is "~"
            || string.Equals(value, "null", StringComparison.OrdinalIgnoreCase);

    private static bool HasExplicitTag(YamlScalarNode scalar)
        => !scalar.Tag.IsEmpty;

    private static bool HasTag(YamlScalarNode scalar, string tag)
        => scalar.Tag.IsGlobal && scalar.Tag.Value == tag;

    private static bool IsNonSpecificString(YamlScalarNode scalar)
        => scalar.Tag.IsNonSpecific;

    private static bool IsQuotedString(YamlScalarNode scalar)
        => scalar.Style is ScalarStyle.SingleQuoted
            or ScalarStyle.DoubleQuoted
            or ScalarStyle.Literal
            or ScalarStyle.Folded;

    private static bool TryGetChild(YamlMappingNode map, string key, out YamlNode value)
    {
        foreach (var (candidate, child) in map)
        {
            if (candidate is YamlScalarNode { Value: { } name } && name == key)
            {
                value = child;
                return true;
            }
        }

        value = null!;
        return false;
    }

    private static void RejectInclude(YamlMappingNode root, string source)
    {
        if (TryGetChild(root, "include", out _))
        {
            throw new CompositionException(
                $"'{source}': 'include' is only supported when loading from a file.");
        }
    }

    private sealed class MutableRow(
        string id,
        string name,
        bool disabled,
        YamlNode? config,
        string source)
    {
        public string Id { get; } = id;

        public string Name { get; set; } = name;

        public bool Disabled { get; set; } = disabled;

        public YamlNode? Config { get; set; } = config;

        public string Source { get; set; } = source;
    }

    private sealed class CompositionBuilder
    {
        private readonly Dictionary<string, MutableRow> _byId = new(StringComparer.Ordinal);
        private readonly Action<string>? _warn;
        private readonly Func<string, bool>? _skipMissingEnablePatchTarget;

        public CompositionBuilder(
            Action<string>? warn = null,
            Func<string, bool>? skipMissingEnablePatchTarget = null)
        {
            _warn = warn;
            _skipMissingEnablePatchTarget = skipMissingEnablePatchTarget;
        }

        public List<MutableRow> Rows { get; } = [];

        public void Append(MutableRow row)
        {
            if (!_byId.TryAdd(row.Id, row))
            {
                throw new CompositionException(
                    $"Duplicate composition row id '{row.Id}' (at {row.Source}).");
            }

            Rows.Add(row);
        }

        public void Override(
            string id,
            string? expectedName,
            string? replacementName,
            bool hasDisabled,
            bool disabled,
            bool hasConfig,
            YamlNode? config,
            string source)
        {
            if (!_byId.TryGetValue(id, out var row))
            {
                var isRetiredEnableOnlyPatch = hasDisabled
                    && !disabled
                    && expectedName is null
                    && replacementName is null
                    && !hasConfig
                    && _skipMissingEnablePatchTarget?.Invoke(id) == true;
                if (id.StartsWith("plugin-", StringComparison.Ordinal) || isRetiredEnableOnlyPatch)
                {
                    var msg = $"warning: skipped patch targeting missing plugin row '{id}' at {source}";
                    if (_warn != null)
                    {
                        _warn(msg);
                    }
                    else
                    {
                        Console.Error.WriteLine(msg);
                    }
                    return;
                }

                throw new CompositionException(
                    $"Patch target row '{id}' does not exist when '{source}' is applied.");
            }

            if (expectedName is not null && expectedName != row.Name)
            {
                throw new CompositionException(
                    $"Patch name mismatch for row '{id}' (expected '{row.Name}', got " +
                    $"'{expectedName}' at {source}).");
            }

            if (replacementName is not null)
            {
                row.Name = replacementName;
            }

            if (hasDisabled)
            {
                row.Disabled = disabled;
            }

            if (hasConfig)
            {
                row.Config = config;
            }

            if (replacementName is not null || hasDisabled || hasConfig)
            {
                row.Source = source;
            }
        }
    }
}
