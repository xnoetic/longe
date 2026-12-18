using Cordis;
using Longe.Novel.Core;
using Longe.Novel.Export;
using Longe.Novel.Export.Local;
using LongePlugins.NovelCore;
using LongePlugins.NovelExport;

namespace Longe.Novel.Export.Tests;

/// <summary>
/// 复用批次：拆掉旧 Boot 之后，作品库与导出的根目录只能由宿主显式传入绝对路径（#122）。
/// 没有配置、只有空白或是相对路径时插件拒绝启动，不回退到 LONGE_HOME 或 ~/.longe，不展开环境变量，也不提供服务。
/// </summary>
public sealed class UnconfiguredRootTests
{
    [Fact]
    public async Task Core_without_a_configured_root_refuses_to_start()
    {
        var context = new Cordis.Context();
        try
        {
            var core = context.Plugin(new NovelCorePlugin(), new NovelCoreOptions());
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => core.Completion);
            Assert.Contains("NovelCoreOptions.Root", Flatten(failure), StringComparison.Ordinal);
            Assert.Null(context.Get<INovelStore>());
        }
        finally
        {
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Export_without_a_configured_root_refuses_to_start()
    {
        var home = Path.Combine(
            Path.GetTempPath(), "longe-novel-export-unconfigured", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        var context = new Cordis.Context();
        try
        {
            var core = context.Plugin(
                new NovelCorePlugin(), new NovelCoreOptions { Root = Path.Combine(home, "novels") });
            await core.Completion;

            var plugin = new NovelExportEntry();
            plugin.AcceptConfig(new NovelExportOptions());
            var handle = context.Plugin(plugin);
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => handle.Completion);
            Assert.Contains("NovelExportOptions.Root", Flatten(failure), StringComparison.Ordinal);
            Assert.Null(context.Get<INovelExportService>());
        }
        finally
        {
            await context.DisposeAsync();
            Directory.Delete(home, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("data/novels")]
    [InlineData("%LONGE_HOME%/novels")]
    public async Task Core_with_a_blank_or_relative_root_refuses_to_start(string root)
    {
        var context = new Cordis.Context();
        try
        {
            var core = context.Plugin(new NovelCorePlugin(), new NovelCoreOptions { Root = root });
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => core.Completion);
            Assert.Contains("NovelCoreOptions.Root", Flatten(failure), StringComparison.Ordinal);
            Assert.Null(context.Get<INovelStore>());
        }
        finally
        {
            await context.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("data/exports")]
    [InlineData("%LONGE_HOME%/exports")]
    public async Task Export_with_a_blank_or_relative_root_refuses_to_start(string root)
    {
        var home = Path.Combine(
            Path.GetTempPath(), "longe-novel-export-unconfigured", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        var context = new Cordis.Context();
        try
        {
            var core = context.Plugin(
                new NovelCorePlugin(), new NovelCoreOptions { Root = Path.Combine(home, "novels") });
            await core.Completion;

            var plugin = new NovelExportEntry();
            plugin.AcceptConfig(new NovelExportOptions { Root = root });
            var handle = context.Plugin(plugin);
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => handle.Completion);
            Assert.Contains("NovelExportOptions.Root", Flatten(failure), StringComparison.Ordinal);
            Assert.Null(context.Get<INovelExportService>());
        }
        finally
        {
            await context.DisposeAsync();
            Directory.Delete(home, recursive: true);
        }
    }

    private static string Flatten(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
            if (current is AggregateException aggregate)
            {
                messages.AddRange(aggregate.InnerExceptions.Select(Flatten));
            }
        }

        return string.Join(" | ", messages);
    }
}
