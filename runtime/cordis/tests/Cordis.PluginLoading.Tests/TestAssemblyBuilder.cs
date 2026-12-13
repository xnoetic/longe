using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cordis.PluginLoading.Tests;

/// <summary>
/// 测试内 Roslyn 编译小 DLL 并手写 .deps.json 的工装。全部产物落临时目录，
/// 便于断言 ALC 内程序集 Location 指向包目录、以及构造私有依赖/冲突/坏字节场景。
/// </summary>
internal static class TestAssemblyBuilder
{
    private static readonly MetadataReference[] BclReferences = LoadBclReferences();

    /// <summary>把 <paramref name="source"/> 编译为名为 <paramref name="assemblyName"/> 的 DLL，写到 <paramref name="outputPath"/>。</summary>
    /// <param name="extraReferences">额外程序集引用路径（如契约 DLL）。</param>
    public static void Compile(string assemblyName, string source, string outputPath,
        params string[] extraReferences)
    {
        var references = new List<MetadataReference>(BclReferences);
        foreach (var reference in extraReferences)
        {
            references.Add(MetadataReference.CreateFromFile(reference));
        }

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Debug));

        var result = compilation.Emit(outputPath);
        if (!result.Success)
        {
            var diagnostics = string.Join(Environment.NewLine,
                result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.GetMessage()));
            throw new InvalidOperationException($"Test compile of '{assemblyName}' failed:{Environment.NewLine}{diagnostics}");
        }
    }

    /// <summary>
    /// 写一个最小 .deps.json，把 <paramref name="dependencyRuntimeFiles"/> 中的
    /// (fileName, assemblyVersion) 放进 entry 的 target/library runtime 段，供
    /// <see cref="System.Runtime.Loader.AssemblyDependencyResolver"/> 与冲突诊断读取。
    /// </summary>
    public static void WriteDepsJson(string depsJsonPath, string entryAssemblyName,
        IReadOnlyList<(string FileName, string? AssemblyVersion, string? PackageVersion)> dependencyRuntimeFiles)
    {
        var target = ".NETCoreApp,Version=v10.0";
        var builder = new StringBuilder();
        builder.Append('{');
        builder.Append("\"runtimeTarget\":{\"name\":\"").Append(target).Append("\",\"signature\":\"\"},");
        builder.Append("\"compilationOptions\":{},");
        builder.Append("\"targets\":{\"").Append(target).Append("\":{");

        // entry library：runtimepack 指向自身 + 依赖引用。
        builder.Append('"').Append(entryAssemblyName).Append("/1.0.0\":{");
        builder.Append("\"dependencies\":{");
        for (var i = 0; i < dependencyRuntimeFiles.Count; i++)
        {
            var (fileName, _, packageVersion) = dependencyRuntimeFiles[i];
            var libName = Path.GetFileNameWithoutExtension(fileName);
            if (i > 0) builder.Append(',');
            builder.Append('"').Append(libName).Append("\":\"").Append(packageVersion ?? "1.0.0").Append('"');
        }
        builder.Append("},");
        builder.Append("\"runtime\":{\"").Append(entryAssemblyName).Append(".dll\":{}}");
        builder.Append('}');

        foreach (var (fileName, assemblyVersion, packageVersion) in dependencyRuntimeFiles)
        {
            var libName = Path.GetFileNameWithoutExtension(fileName);
            builder.Append(",\"").Append(libName).Append('/').Append(packageVersion ?? "1.0.0").Append("\":{");
            builder.Append("\"runtime\":{\"").Append(fileName).Append("\":{");
            if (assemblyVersion is not null)
            {
                builder.Append("\"assemblyVersion\":\"").Append(assemblyVersion).Append("\",\"fileVersion\":\"")
                    .Append(assemblyVersion).Append('"');
            }
            builder.Append("}}}");
        }

        builder.Append("}},");

        // libraries 段：type/serviceable 等元数据，解析器主要读 targets。
        builder.Append("\"libraries\":{");
        builder.Append('"').Append(entryAssemblyName).Append("/1.0.0\":{\"type\":\"project\",\"serviceable\":false,\"sha512\":\"\"}");
        foreach (var (fileName, _, packageVersion) in dependencyRuntimeFiles)
        {
            var libName = Path.GetFileNameWithoutExtension(fileName);
            builder.Append(",\"").Append(libName).Append('/').Append(packageVersion ?? "1.0.0")
                .Append("\":{\"type\":\"reference\",\"serviceable\":false,\"sha512\":\"\"}");
        }
        builder.Append('}');

        builder.Append('}');
        File.WriteAllText(depsJsonPath, builder.ToString());
    }

    private static MetadataReference[] LoadBclReferences()
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                paths.Add(path);
            }
        }

        // 保底把 BCL 关键程序集加入。
        paths.Add(typeof(object).Assembly.Location);
        return paths.Where(p => !string.IsNullOrEmpty(p))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();
    }
}
