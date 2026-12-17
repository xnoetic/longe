using System.Text.Json;
using Cordis;
using Longe.Novel.Core;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// novel-production 安装包入口：manifest 指向本包 Entry（不是外部 provider 类型），
/// 且 Entry 真的转发 Inject/配置/Apply——否则插件加载会在 entry 程序集里 GetType 失败。
/// </summary>
public sealed class NovelProductionExtensionTests
{
    [Fact]
    public void Manifest_CatalogPointsAtThisPackageEntry()
    {
        var manifestPath = LocateManifest();
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var catalog = document.RootElement.GetProperty("catalog")[0];
        Assert.Equal("dev.longe.plugin.novel-production.production",
            catalog.GetProperty("name").GetString());
        var typeName = catalog.GetProperty("type").GetString();
        Assert.Equal("LongePlugins.NovelProduction.NovelProductionEntry", typeName);

        // 类型必须真的在 entry 程序集里（插件加载器按名字 GetType）。
        var entryAssembly = typeof(LongePlugins.NovelProduction.NovelProductionEntry).Assembly;
        var entryType = entryAssembly.GetType(typeName!);
        Assert.NotNull(entryType);
        Assert.True(typeof(IPlugin).IsAssignableFrom(entryType));

        // 配置类型可被解析（manifest configType 与 Entry 的 AcceptConfig 契约一致）。
        Assert.Equal(
            typeof(Longe.Novel.Production.Local.NovelProductionOptions).FullName,
            catalog.GetProperty("configType").GetString());
    }

    [Fact]
    public void Entry_ForwardsDependenciesAndConfigToTheProvider()
    {
        var entry = new LongePlugins.NovelProduction.NovelProductionEntry();
        Assert.Contains(typeof(INovelStore), entry.Inject);
        Assert.True(entry is IConfigurablePlugin);

        // 转发后的配置决定实际可用性：未配置模型路由 = 不可用（不是静默降级）。
        var options = new Longe.Novel.Production.Local.NovelProductionOptions();
        entry.AcceptConfig(options);
        var status = Longe.Novel.Production.Local.LlmNovelGenerationModel.Probe(null, null);
        Assert.False(status.Available);
        Assert.Equal("llm-client-absent", status.Reason);
    }

    private static string LocateManifest()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(
                directory.FullName, "extensions", "longe-plugin-novel-production", "longe-plugin.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("novel-production manifest not found");
    }
}
