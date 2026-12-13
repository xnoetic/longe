using System.Reflection;
using System.Reflection.Emit;

namespace Cordis.Loader.Tests;

public sealed class PluginPackageIdentityTests
{
    [Fact]
    public void Explicit_package_metadata_is_distinct_from_assembly_identity()
    {
        var assembly = Assembly("Actual.Package", "2.3.4-preview.5");
        Assert.Equal(new PluginPackageIdentity("Actual.Package", "2.3.4-preview.5"), PluginPackageIdentity.FromAssembly(assembly));
        Assert.Equal(new Version(99, 0, 0, 0), assembly.GetName().Version);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("package", null)]
    [InlineData(null, "1.0")]
    public void Missing_metadata_never_falls_back_to_assembly_name_or_version(string? name, string? version)
        => Assert.Throws<InvalidOperationException>(() => PluginPackageIdentity.FromAssembly(Assembly(name, version)));

    [Fact]
    public void Duplicate_metadata_is_not_an_arbitrary_first_match()
    {
        var assembly = Assembly("package", "1.0");
        Set(assembly, PluginPackageIdentity.PackageIdMetadataKey, "other");
        Assert.Throws<InvalidOperationException>(() => PluginPackageIdentity.FromAssembly(assembly));
    }

    [Theory]
    [InlineData("", "1")]
    [InlineData("package", " ")]
    [InlineData(" package", "1")]
    [InlineData("package", "1 ")]
    public void Malformed_declared_identity_fails(string name, string version)
        => Assert.ThrowsAny<ArgumentException>(() => new PluginPackageIdentity(name, version));

    private static AssemblyBuilder Assembly(string? name, string? version)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("unrelated") { Version = new Version(99, 0, 0, 0) }, AssemblyBuilderAccess.RunAndCollect);
        if (name is not null) Set(assembly, PluginPackageIdentity.PackageIdMetadataKey, name);
        if (version is not null) Set(assembly, PluginPackageIdentity.PackageVersionMetadataKey, version);
        return assembly;
    }
    private static void Set(AssemblyBuilder assembly, string key, string value)
        => assembly.SetCustomAttribute(new CustomAttributeBuilder(typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!, [key, value]));
}
