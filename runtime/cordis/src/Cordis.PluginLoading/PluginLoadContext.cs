using System.Reflection;
using System.Runtime.Loader;

namespace Cordis.PluginLoading;

/// <summary>
/// 树外插件的可收集加载上下文。承载插件 entry 程序集及其包私有依赖，
/// 卸载时随 <see cref="AssemblyLoadContext.Unload"/> 释放整棵子图（依赖 Cordis
/// “注册即回收”纪律：没有活引用指向本上下文的程序集，GC 才会回收）。
/// </summary>
/// <remarks>
/// <see cref="Load"/> 的三段决策：
/// <list type="number">
/// <item>名字匹配框架前缀 <c>Cordis</c>（<c>Cordis</c> 或 <c>Cordis.*</c>）或宿主注入的共享前缀
/// → 返回 <see langword="null"/> 回落 Default，宿主契约类型标识唯一。</item>
/// <item>Default 上下文已加载同名程序集 → 返回 <see langword="null"/>，共享宿主实例。</item>
/// <item>否则经 <see cref="AssemblyDependencyResolver"/> 读包 <c>.deps.json</c> 解析私有依赖路径并
/// <see cref="AssemblyLoadContext.LoadFromAssemblyPath"/> 加载；解析不到 → <see langword="null"/>。</item>
/// </list>
/// </remarks>
public sealed class PluginLoadContext : AssemblyLoadContext
{
    /// <summary>框架始终共享的程序集根前缀（不可由宿主配置移除）。</summary>
    public const string FrameworkSharedPrefix = "Cordis";

    /// <summary>未显式注入宿主前缀时的默认共享前缀列表。</summary>
    public static IReadOnlyList<string> DefaultSharedPrefixes { get; } = [FrameworkSharedPrefix];

    private readonly AssemblyDependencyResolver _resolver;
    private readonly string[] _sharedPrefixes;

    /// <summary>创建仅带默认框架前缀 <c>Cordis</c> 的可收集上下文，并按 <paramref name="entryPath"/> 建立包私有依赖解析器。</summary>
    /// <param name="name">上下文名称（用于诊断，通常取包 id 或 entry 名）。</param>
    /// <param name="entryPath">插件 entry 程序集的绝对路径；其同目录 <c>.deps.json</c> 描述私有依赖。</param>
    public PluginLoadContext(string name, string entryPath)
        : this(name, entryPath, hostSharedPrefixes: null)
    {
    }

    /// <summary>创建可收集上下文，注入宿主共享程序集前缀，并按 <paramref name="entryPath"/> 建立包私有依赖解析器。</summary>
    /// <param name="name">上下文名称（用于诊断，通常取包 id 或 entry 名）。</param>
    /// <param name="entryPath">插件 entry 程序集的绝对路径；其同目录 <c>.deps.json</c> 描述私有依赖。</param>
    /// <param name="hostSharedPrefixes">宿主额外声明的共享程序集根前缀（如产品层命名空间根）；<c>Cordis</c> 始终自动包含，空白与尾部点号会被归一化。</param>
    public PluginLoadContext(string name, string entryPath, IReadOnlyList<string>? hostSharedPrefixes)
        : base(name, isCollectible: true)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryPath);
        _resolver = new AssemblyDependencyResolver(entryPath);
        _sharedPrefixes = NormalizeSharedPrefixes(hostSharedPrefixes);
    }

    /// <summary>本加载上下文生效的归一化共享前缀集合（始终包含 <see cref="FrameworkSharedPrefix"/>）。</summary>
    public IReadOnlyList<string> SharedPrefixes => _sharedPrefixes;

    /// <summary>按前缀共享 / Default 共享 / 包私有解析的顺序决定加载来源。</summary>
    /// <param name="assemblyName">待解析的程序集名。</param>
    /// <returns>包私有依赖程序集；共享或无法解析时返回 <see langword="null"/>。</returns>
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var simpleName = assemblyName.Name;
        if (simpleName is null)
        {
            return null;
        }

        // 1. 框架与宿主共享前缀：契约类型标识唯一，回落 Default。
        if (IsHostSharedName(simpleName, _sharedPrefixes))
        {
            return null;
        }

        // 2. Default 已加载同名程序集：共享宿主实例，包内同名副本不二次加载。
        if (IsLoadedInDefault(simpleName))
        {
            return null;
        }

        // 3. 包私有依赖：经 .deps.json 解析路径后从包目录加载。
        var resolved = _resolver.ResolveAssemblyToPath(assemblyName);
        return resolved is null ? null : LoadFromAssemblyPath(resolved);
    }

    /// <summary>
    /// 判定程序集简名是否属于宿主共享命名空间（始终包含 <c>Cordis</c>，并检查 <paramref name="hostSharedPrefixes"/>；大小写敏感，要求整段匹配或以 <c>.</c> 分段）。
    /// </summary>
    /// <param name="simpleName">程序集简名。</param>
    /// <param name="hostSharedPrefixes">可选的宿主共享前缀集合。</param>
    /// <returns>属于共享前缀时返回 <see langword="true"/>。</returns>
    public static bool IsHostSharedName(string simpleName, IReadOnlyList<string>? hostSharedPrefixes = null)
    {
        ArgumentNullException.ThrowIfNull(simpleName);

        if (MatchesPrefix(simpleName, FrameworkSharedPrefix))
        {
            return true;
        }

        if (hostSharedPrefixes is null)
        {
            return false;
        }

        for (var i = 0; i < hostSharedPrefixes.Count; i++)
        {
            var raw = hostSharedPrefixes[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var prefix = raw.TrimEnd('.');
            if (prefix.Length > 0 && MatchesPrefix(simpleName, prefix))
            {
                return true;
            }
        }

        return false;
    }

    internal static string[] NormalizeSharedPrefixes(IReadOnlyList<string>? hostSharedPrefixes)
    {
        if (hostSharedPrefixes is null || hostSharedPrefixes.Count == 0)
        {
            return [FrameworkSharedPrefix];
        }

        var normalized = new List<string>(hostSharedPrefixes.Count + 1) { FrameworkSharedPrefix };
        for (var i = 0; i < hostSharedPrefixes.Count; i++)
        {
            var raw = hostSharedPrefixes[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var prefix = raw.TrimEnd('.');
            if (prefix.Length > 0 && !normalized.Contains(prefix, StringComparer.Ordinal))
            {
                normalized.Add(prefix);
            }
        }

        return normalized.ToArray();
    }

    private static bool MatchesPrefix(string simpleName, string prefix) =>
        string.Equals(simpleName, prefix, StringComparison.Ordinal)
        || (simpleName.Length > prefix.Length
            && simpleName[prefix.Length] == '.'
            && simpleName.StartsWith(prefix, StringComparison.Ordinal));

    private static bool IsLoadedInDefault(string simpleName)
    {
        foreach (var loaded in Default.Assemblies)
        {
            if (string.Equals(loaded.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
