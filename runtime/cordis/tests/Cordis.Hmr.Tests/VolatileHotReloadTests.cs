using Cordis;
using Cordis.Loader;

namespace Cordis.Hmr.Tests;

/// <summary>
/// #348 ⑦：HMR 更新路径与 volatile 提交同入口——config watch 驱动的 reconcile
/// 完成 live config 更新后，源码 HMR 替换仍成功。
/// </summary>
public class VolatileHotReloadTests : IAsyncLifetime
{
    private sealed class SecretOptions
    {
        public string Name { get; set; } = "";

        public VolatileRef<string>? ApiKey { get; set; }
    }

    private readonly Context _context = new();
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "longe-hmr-volatile-" + Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    private static string PluginSource(string marker) => $$"""
        using Cordis;
        public sealed class Marker{{marker}}Plugin : Plugin
        {
            protected override void Apply(Context context) { }
        }
        """;

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Source_reload_still_succeeds_after_a_live_volatile_commit()
    {
        var catalog = new PluginCatalog();
        catalog.Register<SecretOptions>("secret", options => Plugin.From<SecretOptions>((_, _) => { }));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(_context, """
            plugins:
              - id: svc
                name: secret
                config: {name: svc, apiKey: old-key}
            """);
        var handle = mounted.HandlesById["svc"];
        var reference = ((SecretOptions)handle.Config!).ApiKey!;

        // config watch → reconcile：与生产 HotReloadCoordinator/ProfileReconciliation
        // 汇流同一 ReplaceCoreAsync 入口，完成 volatile-only live 更新。
        var patchPath = WriteFile("cordis.patch.yml", "patches: []\n");
        await using var coordinator = new HotReloadCoordinator(TimeSpan.FromMilliseconds(10));
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeWatch = await coordinator.WatchConfigAsync(patchPath, async cancellation =>
        {
            var patchYaml = await File.ReadAllTextAsync(patchPath, cancellation);
            await ProfileReconciliation.ReconcileAsync(
                mounted, _context, loader, patchYaml, "test", mounted.Revision,
                cancellation: cancellation);
            refreshed.TrySetResult();
        });

        File.WriteAllText(patchPath, """
            patches:
              - id: svc
                config: {name: svc, apiKey: live-key}
            """);
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await disposeWatch();

        Assert.Same(handle, mounted.HandlesById["svc"]);
        Assert.Equal("live-key", reference.Get());

        // live config 更新之后，源码 HMR 替换仍成功。
        var scriptPath = WriteFile("Marker.cs", PluginSource("First"));
        await using var watcher = new HotReloadWatcher(_context, _directory, debounce: TimeSpan.FromMilliseconds(10));
        await watcher.ReloadAsync(scriptPath);
        Assert.Single(watcher.MountedFiles);

        File.WriteAllText(scriptPath, PluginSource("Second"));
        await watcher.ReloadAsync(scriptPath);
        Assert.Single(watcher.MountedFiles);
    }
}
