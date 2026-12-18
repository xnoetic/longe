using Cordis;
using Longe.DurableTasks;
using Longe.Storage;
using Longe.Storage.Json;
using Longe.TestSupport;
using LongePlugins.DurableTasks;

namespace Longe.PluginExtensions.Tests;

/// <summary>
/// #122：持久任务插件的 home 只取宿主显式传入的绝对路径。没传、只有空白或是相对路径时拒绝启动，
/// 不回退到 <c>LONGE_HOME</c> 或 <c>~/.longe</c>，不展开环境变量，也不在那里建任何东西；
/// <c>TasksDirectory</c> 设置时同样只收绝对路径。
/// </summary>
public sealed class ExplicitHomeTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("data/longe")]
    [InlineData("%LONGE_HOME%")]
    public async Task Home_that_is_not_an_explicit_absolute_path_refuses_to_start(string home)
    {
        var failure = await RefusedAsync(new DurableTaskPluginOptions { Backend = "main", Home = home });
        Assert.Contains("DurableTaskPluginOptions.Home", failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unset_home_refuses_and_creates_nothing_under_LONGE_HOME()
    {
        var legacyHome = OwnerOnlyTempDirectory.Create("longe-dt-legacy-home-");
        try
        {
            Environment.SetEnvironmentVariable("LONGE_HOME", legacyHome);
            var failure = await RefusedAsync(new DurableTaskPluginOptions { Backend = "main" });
            Assert.Contains("explicit absolute directory in DurableTaskPluginOptions.Home", failure, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFileSystemEntries(legacyHome));
        }
        finally
        {
            TestEnvironmentIsolation.RestoreHome();
            Directory.Delete(legacyHome, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("tasks")]
    public async Task Tasks_directory_that_is_set_must_be_absolute(string tasksDirectory)
    {
        var home = OwnerOnlyTempDirectory.Create("longe-dt-home-");
        try
        {
            var failure = await RefusedAsync(new DurableTaskPluginOptions
            {
                Backend = "main",
                Home = home,
                TasksDirectory = tasksDirectory,
            });
            Assert.Contains("DurableTaskPluginOptions.TasksDirectory", failure, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFileSystemEntries(home));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task Absolute_home_and_tasks_directory_start_as_before()
    {
        var root = OwnerOnlyTempDirectory.Create("longe-dt-absolute-");
        try
        {
            var tasks = Path.Combine(root, "elsewhere", "tasks");
            await using (var context = new Context())
            {
                context.Provide<IStorageHub>(new StorageHub());
                var json = context.Plugin(new JsonStoragePlugin(
                    "main",
                    new JsonStorageOptions { Directory = OwnerOnlyTestDirectory.Ensure(Path.Combine(root, "storage")) }));
                await json.Completion;
                var handle = context.Plugin(new DurableTasksPlugin(new DurableTaskPluginOptions
                {
                    Backend = "main",
                    Home = OwnerOnlyTestDirectory.Ensure(Path.Combine(root, "home")),
                    TasksDirectory = tasks,
                    Composition = "test",
                    PassiveReportEveryRounds = int.MaxValue,
                }));
                await handle.Completion;
                Assert.NotNull(context.Get<IDurableTasks>());
                Assert.True(Directory.Exists(tasks));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<string> RefusedAsync(DurableTaskPluginOptions options)
    {
        await using var context = new Context();
        context.Provide<IStorageHub>(new StorageHub());
        var handle = context.Plugin(new DurableTasksPlugin(options));
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => handle.Completion);
        Assert.Null(context.Get<IDurableTasks>());
        return Flatten(failure);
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
