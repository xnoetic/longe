using System.Reflection;
using System.Runtime.Loader;
using Cordis.PluginLoading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cordis.Scripting;

/// <summary>
/// The result of one compilation: an assembly loaded into its own collectible
/// <see cref="AssemblyLoadContext"/>. Dispose to request unloading — the
/// assembly is only reclaimed once no live reference (plugin instance, event
/// handler, static cache) points into it; that is exactly the Cordis
/// "everything registered is reclaimable" discipline.
/// </summary>
public sealed class CompiledScript : IDisposable, IAsyncDisposable
{
    private readonly AssemblyLoadContext _alc;
    private readonly RetiredArtifactTracker? _retired;
    private readonly string _source;
    private readonly string? _packageId;
    private readonly long _generation;
    private readonly object _disposeGate = new();
    private bool _unloadRequested;

    internal CompiledScript(AssemblyLoadContext alc, Assembly assembly,
        RetiredArtifactTracker? retired, string source, string? packageId, long generation)
    {
        _alc = alc;
        Assembly = assembly;
        _retired = retired;
        _source = source;
        _packageId = packageId;
        _generation = generation;
    }

    /// <summary>The compiled assembly (valid until <see cref="DisposeAsync"/>).</summary>
    public Assembly Assembly { get; }

    /// <summary>owner tracker 在编译时分配的 exact artifact generation。</summary>
    public long Generation => _generation;

    /// <summary>
    /// The collectible context backing <see cref="Assembly"/>. Exposed for
    /// unload diagnostics (e.g. asserting reclamation); treat it as read-only.
    /// </summary>
    public AssemblyLoadContext LoadContext => _alc;

    /// <summary>Instantiates the single public, non-abstract <see cref="IPlugin"/> implementation.</summary>
    /// <exception cref="ScriptCompilationException">No or multiple plugin types found, or instantiation failed.</exception>
    public IPlugin CreatePlugin()
    {
        Type[] types;
        try
        {
            types = Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            throw new ScriptCompilationException(
                "Failed to load compiled types: " + string.Join("; ",
                    ex.LoaderExceptions.Where(e => e is not null).Select(e => e!.Message)), ex);
        }

        var candidates = types
            .Where(t => t is { IsInterface: false, IsAbstract: false, IsPublic: true } && typeof(IPlugin).IsAssignableFrom(t))
            .ToArray();

        if (candidates.Length == 0)
        {
            throw new ScriptCompilationException(
                $"The script assembly contains no public non-abstract {nameof(IPlugin)} implementation.");
        }

        if (candidates.Length > 1)
        {
            throw new ScriptCompilationException(
                "The script assembly contains multiple IPlugin implementations: " +
                string.Join(", ", candidates.Select(t => t.FullName)) + "; exactly one is expected.");
        }

        try
        {
            return (IPlugin)Activator.CreateInstance(candidates[0])!;
        }
        catch (Exception ex)
        {
            throw new ScriptCompilationException(
                $"Failed to construct plugin '{candidates[0].FullName}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Requests unloading of the collectible context synchronously. Actual reclamation
    /// happens at the next GC that finds no live references into the assembly.
    /// </summary>
    public void Dispose()
    {
        lock (_disposeGate)
        {
            if (!_unloadRequested)
            {
                _alc.Unload();
                _unloadRequested = true;
                _retired?.RecordUnload(_alc, _source, _packageId, _generation);
            }
        }
    }

    /// <summary>
    /// Requests unloading of the collectible context. Actual reclamation
    /// happens at the next GC that finds no live references into the assembly.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Compiles C# plugin sources into collectible assemblies. Scripts reference
/// the host's trusted-platform assemblies plus every assembly already loaded
/// in the default context, so they can use both the BCL and any loaded
/// Cordis/Longe package. The script contract: exactly one public non-abstract
/// type implementing <see cref="IPlugin"/> with a parameterless constructor.
/// </summary>
public sealed class ScriptCompiler
{
    /// <summary>Compiles <paramref name="source"/> into a fresh collectible assembly.</summary>
    /// <exception cref="ScriptCompilationException">Compilation failed; the message lists diagnostics.</exception>
    /// <param name="source">待编译的 C#。</param>
    /// <param name="assemblyName">可选程序集名称。</param>
    /// <param name="retiredArtifacts">owner 的共享弱退休诊断；卸载请求成功后自动登记。</param>
    /// <param name="sourceLabel">detached 来源标签，缺省使用程序集名称。</param>
    /// <param name="packageId">可选动态包 stable id。</param>
    public CompiledScript Compile(string source, string? assemblyName = null,
        RetiredArtifactTracker? retiredArtifacts = null, string? sourceLabel = null, string? packageId = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);

        var name = string.IsNullOrEmpty(assemblyName)
            ? "Cordis.Dynamic." + Guid.NewGuid().ToString("N")
            : assemblyName!;

        var compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source)],
            CreateReferences(),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Debug,
                allowUnsafe: true));

        using var peStream = new MemoryStream();
        var result = compilation.Emit(peStream);
        if (!result.Success)
        {
            var diagnostics = string.Join(Environment.NewLine,
                result.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => $"  {d.GetMessage()} (at {d.Location.GetLineSpan().StartLinePosition.Line + 1})"));
            throw new ScriptCompilationException(
                $"Compilation of '{name}' failed:{Environment.NewLine}{diagnostics}");
        }

        peStream.Position = 0;
        var generation = retiredArtifacts?.NextGeneration() ?? 0;
        var alc = new AssemblyLoadContext(name, isCollectible: true);
        try
        {
            var assembly = alc.LoadFromStream(peStream);
            return new CompiledScript(alc, assembly, retiredArtifacts, sourceLabel ?? name, packageId, generation);
        }
        catch (Exception ex)
        {
            alc.Unload();
            retiredArtifacts?.RecordUnload(alc, sourceLabel ?? name, packageId, generation);
            throw new ScriptCompilationException($"Failed to load compiled assembly '{name}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The assembly file paths a script compiles against right now: the trusted
    /// platform assemblies plus every non-dynamic assembly already loaded in the
    /// default context. Exposed so tooling (the console's script lab) can show
    /// exactly what a pasted script may reference. Sorted for display.
    /// </summary>
    public static IReadOnlyList<string> ScriptVisibleAssemblyPaths()
    {
        var paths = CollectReferencePaths();
        var sorted = paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        return sorted;
    }

    private static HashSet<string> CollectReferencePaths()
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);

        // The framework's trusted-platform assemblies (BCL surface).
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                paths.Add(path);
            }
        }

        // Everything already loaded in the default context — Cordis itself and
        // any package the host uses, so scripts see the same types as the host.
        // GetAssemblies() 枚举的是整个 AppDomain：collectible ALC（插件包等）里
        // Location 非空的程序集也进来，但脚本 ALC 只回退 Default 解析——引用它们
        // 会得到“编译过但运行时解析失败”的程序集，必须按 LoadContext 限定 Default。
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!assembly.IsDynamic
                && !string.IsNullOrEmpty(assembly.Location)
                && AssemblyLoadContext.GetLoadContext(assembly) == AssemblyLoadContext.Default)
            {
                paths.Add(assembly.Location);
            }
        }

        return paths;
    }

    private static IReadOnlyList<MetadataReference> CreateReferences() =>
        CollectReferencePaths()
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray();
}
