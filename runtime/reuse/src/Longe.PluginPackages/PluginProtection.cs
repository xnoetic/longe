namespace Longe.PluginPackages;

/// <summary>
/// 受保护的内置 catalog name（与上游 <c>protectedModules</c> 同位）：它们承载插件管理、
/// Web 服务与类型注册本身，不能被插件包替换或经管理面停用。准入与管理面共用这一份定义。
/// </summary>
public static class PluginProtection
{
    /// <summary>受保护 name 集合。</summary>
    public static IReadOnlySet<string> ProtectedNames { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "plugin-packages",
        "plugin-inventory",
        "web-server",
        "web-frontend",
        "web-client",
        "web-client-registry",
        "api-remotes",
        "typert-registry",
        "typert-loader",
        "tools",
        "evolution",
        "evolution-shadow",
        "evolution-tools",
        "evolution-web",
    };

    /// <summary>判定一个 catalog name 是否受保护。</summary>
    /// <param name="name">catalog name。</param>
    /// <returns>受保护时为 <see langword="true"/>。</returns>
    public static bool IsProtected(string name) => ProtectedNames.Contains(name);
}
