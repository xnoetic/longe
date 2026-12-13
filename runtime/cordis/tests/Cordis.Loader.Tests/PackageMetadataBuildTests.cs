using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Xml.Linq;

namespace Cordis.Loader.Tests;

public sealed class PackageMetadataBuildTests
{
    [Fact]
    public async Task Release_incremental_rebuild_and_publish_emit_actual_package_properties()
    {
        var directory = Directory.CreateTempSubdirectory("cordis-package-metadata-").FullName;
        try
        {
            var project = new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0")),
                new XElement("Import", new XAttribute("Project", TargetsPath()))));
            await File.WriteAllTextAsync(Path.Combine(directory, "Probe.csproj"), project.ToString());
            await File.WriteAllTextAsync(Path.Combine(directory, "Probe.cs"), "internal sealed class Probe { }");
            await Run(directory, "build", "-c", "Release", "-m:1", "-p:PackageId=Declared.Package", "-p:PackageVersion=2.3.4");
            var assembly = Path.Combine(directory, "bin", "Release", "net10.0", "Probe.dll");
            Assert.Equal(new PluginPackageIdentity("Declared.Package", "2.3.4"), Read(assembly));
            await Run(directory, "build", "-c", "Release", "-m:1", "--no-restore", "-p:PackageId=Declared.Package", "-p:PackageVersion=2.3.5-preview.1");
            Assert.Equal(new PluginPackageIdentity("Declared.Package", "2.3.5-preview.1"), Read(assembly));
            await Run(directory, "publish", "-c", "Release", "--no-restore", "-p:PackageId=Declared.Package", "-p:PackageVersion=2.3.5-preview.1");
            Assert.Equal(new PluginPackageIdentity("Declared.Package", "2.3.5-preview.1"),
                Read(Path.Combine(directory, "bin", "Release", "net10.0", "publish", "Probe.dll")));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static string TargetsPath([CallerFilePath] string source = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "Directory.Build.targets"));

    private static PluginPackageIdentity Read(string path)
    {
        var context = new AssemblyLoadContext("package-metadata-test", isCollectible: true);
        try
        {
            using var stream = new MemoryStream(File.ReadAllBytes(path));
            return PluginPackageIdentity.FromAssembly(context.LoadFromStream(stream));
        }
        finally { context.Unload(); }
    }

    private static async Task Run(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        Assert.True(process.ExitCode == 0, await output + await error);
    }
}
