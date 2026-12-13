using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

namespace Cordis.PluginLoading;

/// <summary>
/// 一次树外插件加载的生命周期持有者：把 entry 程序集装进独立可收集的
/// <see cref="PluginLoadContext"/>。形状对齐 <c>Cordis.Scripting.CompiledScript</c>——
/// <see cref="DisposeAsync"/> 幂等地请求卸载，程序集只在没有任何活引用（插件实例、事件
/// 处理器、静态缓存）指向它时才被 GC 回收，正是 Cordis “注册即回收” 纪律。
/// </summary>
public sealed class PluginAssembly : IAsyncDisposable
{
    private readonly PluginLoadContext _alc;
    private readonly RetiredArtifactTracker _retired;
    private readonly string _source;
    private readonly string _packageId;
    private readonly long _generation;
    private readonly object _disposeGate = new();
    private bool _unloadRequested;

    private PluginAssembly(PluginLoadContext alc, Assembly assembly,
        RetiredArtifactTracker retired, string source, string packageId, long generation)
    {
        _alc = alc;
        Assembly = assembly;
        _retired = retired;
        _source = source;
        _packageId = packageId;
        _generation = generation;
    }

    /// <summary>加载得到的 entry 程序集（<see cref="DisposeAsync"/> 前有效）。</summary>
    public Assembly Assembly { get; }

    /// <summary>承载 <see cref="Assembly"/> 的可收集上下文；仅供卸载诊断（如断言回收），视为只读。</summary>
    public AssemblyLoadContext LoadContext => _alc;

    /// <summary>owner tracker 在加载时分配的 exact artifact generation；重试卸载不分配新值。</summary>
    public long Generation => _generation;

    /// <summary>
    /// 把 <paramref name="entryPath"/> 的 entry 程序集加载进新建的可收集上下文。
    /// 加载前读取包 <c>.deps.json</c>，把声明的依赖与 Default 已加载集比对，同名程序集经
    /// <paramref name="conflictSink"/> 上报（宿主优先、不双份加载）。加载失败立即 Unload、
    /// 记账并抛出，不留残留上下文。
    /// </summary>
    /// <param name="entryPath">entry 程序集的绝对路径。</param>
    /// <param name="packageId">插件包 stable id，用于诊断与退休记录。</param>
    /// <param name="tracker">共享弱退休诊断；卸载请求成功后自动登记。</param>
    /// <param name="conflictSink">可选依赖冲突回调；每个同名依赖上报一次。</param>
    /// <param name="hostSharedPrefixes">宿主额外注入的共享程序集根前缀（<c>Cordis</c> 始终自动包含）。</param>
    /// <returns>持有加载结果的 <see cref="PluginAssembly"/>。</returns>
    /// <exception cref="ArgumentException"><paramref name="entryPath"/> 或 <paramref name="packageId"/> 为空。</exception>
    public static ValueTask<PluginAssembly> LoadAsync(string entryPath, string packageId,
        RetiredArtifactTracker tracker, Action<PluginDependencyConflict>? conflictSink = null,
        IReadOnlyList<string>? hostSharedPrefixes = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryPath);
        ArgumentException.ThrowIfNullOrEmpty(packageId);
        ArgumentNullException.ThrowIfNull(tracker);

        var sharedPrefixes = PluginLoadContext.NormalizeSharedPrefixes(hostSharedPrefixes);

        // 加载前冲突诊断：包私有 deps.json 声明的程序集若已在 Default 加载，宿主优先。
        ReportDependencyConflicts(entryPath, packageId, conflictSink, sharedPrefixes);

        var generation = tracker.NextGeneration();
        var context = new PluginLoadContext(packageId, entryPath, sharedPrefixes);
        try
        {
            var assembly = context.LoadFromAssemblyPath(entryPath);
            return ValueTask.FromResult(
                new PluginAssembly(context, assembly, tracker, entryPath, packageId, generation));
        }
        catch (Exception ex)
        {
            context.Unload();
            tracker.RecordUnload(context, entryPath, packageId, generation);
            throw new PluginLoadException(
                $"Failed to load plugin assembly for package '{packageId}' from '{entryPath}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// 请求卸载可收集上下文。真正的回收发生在下一次 GC 找不到任何指向本程序集的活引用时。
    /// 幂等：仅首次调用会 <see cref="AssemblyLoadContext.Unload"/> 并记账。
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            if (!_unloadRequested)
            {
                _alc.Unload();
                _unloadRequested = true;
                _retired.RecordUnload(_alc, _source, _packageId, _generation);
            }
        }

        return ValueTask.CompletedTask;
    }

    private static void ReportDependencyConflicts(
        string entryPath, string packageId, Action<PluginDependencyConflict>? conflictSink,
        IReadOnlyList<string> sharedPrefixes)
    {
        if (conflictSink is null)
        {
            return;
        }

        var declared = DepsJson.ReadDeclaredAssemblies(entryPath);
        if (declared.Count == 0)
        {
            return;
        }

        var hostVersions = SnapshotDefaultAssemblyVersions();
        foreach (var (name, packageVersion) in declared)
        {
            // 宿主框架前缀本就回落 Default，不算包私有冲突。
            if (PluginLoadContext.IsHostSharedName(name, sharedPrefixes))
            {
                continue;
            }

            if (hostVersions.TryGetValue(name, out var hostVersion))
            {
                conflictSink(new PluginDependencyConflict(packageId, name, hostVersion, packageVersion));
            }
        }
    }

    private static Dictionary<string, string?> SnapshotDefaultAssemblyVersions()
    {
        var versions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var loaded in AssemblyLoadContext.Default.Assemblies)
        {
            var loadedName = loaded.GetName();
            if (loadedName.Name is { } name)
            {
                versions[name] = loadedName.Version?.ToString();
            }
        }

        return versions;
    }
}

/// <summary>树外插件 entry 程序集加载失败的载体；内层原始异常保留在 <see cref="Exception.InnerException"/>。</summary>
public sealed class PluginLoadException : Exception
{
    /// <summary>用消息与可选内层异常构造。</summary>
    public PluginLoadException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>解析插件包 <c>.deps.json</c>，提取声明依赖的 (assembly simple name, version)。零外部依赖，只读 BCL <see cref="JsonDocument"/>。</summary>
internal static class DepsJson
{
    /// <summary>
    /// 读取 <paramref name="entryPath"/> 同目录的 <c>&lt;entry&gt;.deps.json</c>，从 <c>targets</c> 段的
    /// runtime 文件收集程序集名与版本。找不到文件或格式异常时返回空表（冲突诊断是尽力而为，不因坏 deps 阻断加载）。
    /// </summary>
    public static IReadOnlyList<(string Name, string? Version)> ReadDeclaredAssemblies(string entryPath)
    {
        var depsPath = Path.ChangeExtension(entryPath, ".deps.json");
        if (!File.Exists(depsPath))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(depsPath));
            if (!document.RootElement.TryGetProperty("targets", out var targets)
                || targets.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            // name → version；同名以首见非空版本为准。
            var declared = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in targets.EnumerateObject())
            {
                if (target.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var library in target.Value.EnumerateObject())
                {
                    CollectRuntimeAssemblies(library.Value, declared);
                }
            }

            return declared.Select(pair => (pair.Key, pair.Value)).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
        catch (IOException)
        {
            return [];
        }
    }

    private static void CollectRuntimeAssemblies(JsonElement library, Dictionary<string, string?> declared)
    {
        if (library.ValueKind != JsonValueKind.Object
            || !library.TryGetProperty("runtime", out var runtime)
            || runtime.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var file in runtime.EnumerateObject())
        {
            var name = Path.GetFileNameWithoutExtension(file.Name.Replace('\\', '/'));
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            string? version = null;
            if (file.Value.ValueKind == JsonValueKind.Object
                && file.Value.TryGetProperty("assemblyVersion", out var assemblyVersion)
                && assemblyVersion.ValueKind == JsonValueKind.String)
            {
                version = assemblyVersion.GetString();
            }

            if (!declared.TryGetValue(name, out var existing) || existing is null)
            {
                declared[name] = version;
            }
        }
    }
}
