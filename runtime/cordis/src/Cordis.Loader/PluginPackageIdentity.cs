using System.Reflection;

namespace Cordis.Loader;

/// <summary>插件注册入口所属发行包的不可变身份；不从 assembly version 或 factory 推断。</summary>
public sealed record PluginPackageIdentity
{
    /// <summary>构建产物中显式保存的 PackageId metadata key。</summary>
    public const string PackageIdMetadataKey = "Cordis.PackageId";
    /// <summary>构建产物中显式保存的 PackageVersion metadata key。</summary>
    public const string PackageVersionMetadataKey = "Cordis.PackageVersion";

    /// <summary>创建已声明的 package identity；两个字段均必须是无首尾空白的非空值。</summary>
    public PluginPackageIdentity(string name, string version)
    {
        Validate(name, nameof(name));
        Validate(version, nameof(version));
        Name = name;
        Version = version;
    }

    /// <summary>实际发行包名。</summary>
    public string Name { get; }
    /// <summary>实际发行包版本。</summary>
    public string Version { get; }

    /// <summary>读取明确指定的 owning assembly 的构建 metadata；缺失或重复均失败。</summary>
    public static PluginPackageIdentity FromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        return new(Read(PackageIdMetadataKey), Read(PackageVersionMetadataKey));

        string Read(string key)
        {
            var matches = metadata.Where(item => item.Key == key).ToArray();
            if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].Value))
                throw new InvalidOperationException($"Package provenance requires exactly one nonempty '{key}' on '{assembly.GetName().Name}'.");
            return matches[0].Value!;
        }
    }

    private static void Validate(string value, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        if (value != value.Trim()) throw new ArgumentException("Package identity must not contain leading or trailing whitespace.", name);
    }
}
