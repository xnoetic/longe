namespace Longe.Core;

/// <summary>
/// Locates one installed tree-external plugin package's directory — the install directory
/// holding its manifest and assemblies — by package id and version. The consumer-side
/// analog of upstream <c>pluginPackages.packageOf(name, baseUrl).dir</c>, kept to a narrow
/// contract so consumers do not need the package-management assembly.
/// </summary>
public interface IPackageDirectoryLocator
{
    /// <param name="packageId">Released package id.</param>
    /// <param name="version">Package version.</param>
    /// <returns>
    /// The absolute install directory, or <see langword="null"/> when that package is not installed.
    /// </returns>
    string? DirectoryOf(string packageId, string version);
}
