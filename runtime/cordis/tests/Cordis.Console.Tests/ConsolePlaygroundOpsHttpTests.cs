using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cordis.Hmr;
using Cordis.Loader;
using Cordis.Scripting;
using Cordis.Supervision;

namespace Cordis.Console.Tests;

/// <summary>
/// #195 playground 面的新控制操作：`script/assemblies`、`packages/source`、
/// `packages/run-version`、`patch/env`，以及 `state` 的 packages.versions /
/// hmr / retired 投影。全部经真实 Kestrel 端点走一遍。
/// </summary>
public class ConsolePlaygroundOpsHttpTests
{
    private const string Composition = """
        plugins:
          - id: lifecycle-supervisor
            name: lifecycle-supervisor
          - id: console
            name: console
            config:
              host: "127.0.0.1"
              port: 0
        """;

    /// <summary>脚本可见的服务契约（与动态脚本同 assembly 即可跨 ALC 判别）。</summary>
    public interface IVersionMarker
    {
        int Version { get; }
    }

    private static string Source(int version) => $$"""
        public sealed class MarkerPlugin : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context)
                => context.Provide<Cordis.Console.Tests.ConsolePlaygroundOpsHttpTests.IVersionMarker>(
                    new Marker({{version}}));

            private sealed class Marker(int version) : Cordis.Console.Tests.ConsolePlaygroundOpsHttpTests.IVersionMarker
            {
                public int Version => version;
            }
        }
        """;

    private static async Task<(Context Context, MountedComposition Mounted, string Url)> BootAsync()
    {
        var catalog = new PluginCatalog();
        catalog.Register("lifecycle-supervisor", () => new LifecycleSupervisorPlugin());
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        var context = new Context();
        var loader = new CompositionLoader(catalog, _ => null);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        var mounted = await loader.LoadAsync(context, Composition);
        management.Attach(mounted);
        await context.StartAsync();
        return (context, mounted, context.Require<IConsoleEndpoint>().Url);
    }

    [Fact]
    public async Task Script_assemblies_returns_existing_reference_paths()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            using var response = await http.PostAsJsonAsync(url + "/api/cordis/script/assemblies", new { });
            response.EnsureSuccessStatusCode();
            var assemblies = await response.Content.ReadFromJsonAsync<string[]>();
            Assert.NotNull(assemblies);
            Assert.NotEmpty(assemblies);
            Assert.Contains(assemblies,
                path => string.Equals(Path.GetFileName(path), "Cordis.dll", StringComparison.Ordinal));
            Assert.All(assemblies,
                path => Assert.True(File.Exists(path), $"missing reference: {path}"));
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Packages_source_round_trips_each_defined_version_and_rejects_unknown()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            var first = await http.PostAsJsonAsync(url + "/api/cordis/packages/define",
                new { pluginId = "probe", source = Source(1) });
            first.EnsureSuccessStatusCode();
            var second = await http.PostAsJsonAsync(url + "/api/cordis/packages/define",
                new { pluginId = "probe", source = Source(2) });
            second.EnsureSuccessStatusCode();
            Assert.Equal(1, (await first.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("version").GetInt32());
            Assert.Equal(2, (await second.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("version").GetInt32());

            var v1 = await (await http.PostAsJsonAsync(url + "/api/cordis/packages/source",
                new { pluginId = "probe", version = 1 })).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, v1.GetProperty("version").GetInt32());
            Assert.Equal(Source(1), v1.GetProperty("serverSource").GetString());
            Assert.Equal(JsonValueKind.Null, v1.GetProperty("clientSource").ValueKind);
            var v2 = await (await http.PostAsJsonAsync(url + "/api/cordis/packages/source",
                new { pluginId = "probe", version = 2 })).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(2, v2.GetProperty("version").GetInt32());
            Assert.Equal(Source(2), v2.GetProperty("serverSource").GetString());

            // 越界版本与未知包都被结构化拒绝（ArgumentException → 400），不是 404/500。
            var unknownVersion = await http.PostAsJsonAsync(url + "/api/cordis/packages/source",
                new { pluginId = "probe", version = 9 });
            Assert.Equal(HttpStatusCode.BadRequest, unknownVersion.StatusCode);
            var unknownPackage = await http.PostAsJsonAsync(url + "/api/cordis/packages/source",
                new { pluginId = "ghost", version = 1 });
            Assert.Equal(HttpStatusCode.BadRequest, unknownPackage.StatusCode);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Run_version_runs_the_named_version_not_the_latest()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            (await http.PostAsJsonAsync(url + "/api/cordis/packages/define",
                new { pluginId = "probe", source = Source(1) })).EnsureSuccessStatusCode();
            (await http.PostAsJsonAsync(url + "/api/cordis/packages/define",
                new { pluginId = "probe", source = Source(2) })).EnsureSuccessStatusCode();

            var runLatest = await http.PostAsJsonAsync(url + "/api/cordis/packages/run-version",
                new { pluginId = "probe", version = 2 });
            runLatest.EnsureSuccessStatusCode();
            Assert.False(string.IsNullOrEmpty(
                (await runLatest.Content.ReadFromJsonAsync<JsonElement>())
                    .GetProperty("runId").GetString()));
            Assert.Equal(2, context.Require<IVersionMarker>().Version);

            // 显式挑回旧版本：registry 事务化 swap 后权威 current 与服务值都必须是 v1。
            var runV1 = await http.PostAsJsonAsync(url + "/api/cordis/packages/run-version",
                new { pluginId = "probe", version = 1 });
            runV1.EnsureSuccessStatusCode();
            Assert.Equal(1, context.Require<IVersionMarker>().Version);
            var packages = context.Require<DynamicPackageRegistry>();
            var package = Assert.Single(packages.List());
            Assert.Equal(DynamicPackagePhase.Active, package.Phase);
            Assert.Equal(1, package.CurrentVersion);

            // 未定义版本结构化拒绝。
            var unknown = await http.PostAsJsonAsync(url + "/api/cordis/packages/run-version",
                new { pluginId = "probe", version = 7 });
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Packages_define_forwards_clientSource_and_state_projects_it() // #474
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            // #474：packages/define 必须把 body 的 clientSource 传给 Define 的第五参，
            // 且 state 的 Version() 投影必须携带 ClientSource——否则 client 半侧永不可达。
            var defined = await http.PostAsJsonAsync(url + "/api/cordis/packages/define",
                new { pluginId = "probe", source = Source(1), clientSource = "export const x = 1;" });
            defined.EnsureSuccessStatusCode();

            var source = await (await http.PostAsJsonAsync(url + "/api/cordis/packages/source",
                new { pluginId = "probe", version = 1 })).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("export const x = 1;", source.GetProperty("clientSource").GetString());

            // run 让 current 非 null，state 投影的 Version() 必须携带 clientSource。
            (await http.PostAsJsonAsync(url + "/api/cordis/packages/run",
                new { pluginId = "probe" })).EnsureSuccessStatusCode();
            var state = await (await http.GetAsync(url + "/api/cordis/state"))
                .Content.ReadFromJsonAsync<JsonElement>();
            var package = state.GetProperty("packages").EnumerateArray().Single();
            Assert.Equal("export const x = 1;",
                package.GetProperty("current").GetProperty("clientSource").GetString());
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Theory] // #475
    [InlineData("packages/run-version")]
    [InlineData("packages/source")]
    public async Task Packages_version_over_int32_is_rejected_with_structured_400_not_500(string operation)
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            (await http.PostAsJsonAsync(url + "/api/cordis/packages/define",
                new { pluginId = "probe", source = Source(1) })).EnsureSuccessStatusCode();

            // #475：version 超 int32 域必须走参数非法 400（统一 {error} 通道），
            // checked((int)long) 的 OverflowException 不在白名单会逃逸成无结构 500。
            var response = await http.PostAsJsonAsync(url + "/api/cordis/" + operation,
                new { pluginId = "probe", version = (long)int.MaxValue + 1 });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(body.TryGetProperty("error", out var error) && error.GetString()!.Length > 0);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Patch_env_returns_variable_table_resolved_yaml_and_apply_identical_error()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            // 本 Boot 的 loader resolver 恒为 null：变量一律 unset，fallback 生效。
            var preview = await http.PostAsJsonAsync(url + "/api/cordis/patch/env", new
            {
                // flow mapping 里 ${} 必须加引号，否则 } 会提前闭合 mapping。
                yaml = "plugins:\n  - { id: a, name: console, config: { v: \"${LONGE_TEST_MISSING:-fb}\", w: ok } }",
            });
            preview.EnsureSuccessStatusCode();
            var body = await preview.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Null, body.GetProperty("error").ValueKind);
            Assert.Contains("fb", body.GetProperty("resolvedYaml").GetString());
            var variable = Assert.Single(body.GetProperty("variables").EnumerateArray());
            Assert.Equal("LONGE_TEST_MISSING", variable.GetProperty("name").GetString());
            Assert.Equal("fb", variable.GetProperty("fallback").GetString());
            Assert.False(variable.GetProperty("isSet").GetBoolean());
            Assert.Equal("fb", variable.GetProperty("resolved").GetString());

            // 未设置且无 fallback：变量表仍然完整，error 与真实 apply 的替换失败一致。
            var failing = await http.PostAsJsonAsync(url + "/api/cordis/patch/env", new
            {
                yaml = "plugins:\n  - { id: a, name: console, config: { v: \"${LONGE_TEST_MISSING}\" } }",
            });
            failing.EnsureSuccessStatusCode();
            var failedBody = await failing.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Null, failedBody.GetProperty("resolvedYaml").ValueKind);
            Assert.Contains("LONGE_TEST_MISSING", failedBody.GetProperty("error").GetString());
            var failedVariable = Assert.Single(failedBody.GetProperty("variables").EnumerateArray());
            Assert.False(failedVariable.GetProperty("isSet").GetBoolean());
            Assert.Equal(JsonValueKind.Null, failedVariable.GetProperty("resolved").ValueKind);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task State_without_watcher_projects_null_hmr_and_empty_retired()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            var state = await http.GetFromJsonAsync<JsonElement>(url + "/api/cordis/state");
            Assert.Equal("console", state.GetProperty("selfRowId").GetString());
            Assert.Equal(JsonValueKind.Null, state.GetProperty("hmr").ValueKind);
            Assert.Empty(state.GetProperty("retired").EnumerateArray());
            Assert.Empty(state.GetProperty("packages").EnumerateArray());
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    private const string WatchedSource = """
        public sealed class WatchedPlugin : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context) { }
        }
        """;

    [Fact]
    public async Task State_projects_package_versions_hmr_snapshot_and_retired_artifacts()
    {
        var (context, mounted, url) = await BootAsync();
        // watcher 由宿主在 --watch 下 provide（Program.cs）；控制台只是惰性解析。
        // 测试把一个真实 watcher provide 进同一 context，并产生一次 reload，
        // 让 hmr.files 与 hmr 名下的 retired 都有实际内容可投影。
        var dir = Path.Combine(Path.GetTempPath(), "longe-console-hmr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var watchedFile = Path.Combine(dir, "watch.cs");
        File.WriteAllText(watchedFile, WatchedSource);
        var watcher = new HotReloadWatcher(context, dir);
        context.Provide(watcher);
        try
        {
            await watcher.StartAsync();
            await watcher.ReloadAsync(watchedFile);

            using var http = new HttpClient();
            (await http.PostAsJsonAsync(url + "/api/cordis/packages/define",
                new { pluginId = "probe", source = Source(1) })).EnsureSuccessStatusCode();

            var state = await http.GetFromJsonAsync<JsonElement>(url + "/api/cordis/state");
            var package = Assert.Single(state.GetProperty("packages").EnumerateArray());
            Assert.Equal("probe", package.GetProperty("pluginId").GetString());
            Assert.Equal("defined", package.GetProperty("phase").GetString());
            Assert.Equal(1, Assert.Single(package.GetProperty("versions").EnumerateArray()).GetInt32());
            Assert.Equal(JsonValueKind.Null, package.GetProperty("current").ValueKind);

            var hmr = state.GetProperty("hmr");
            Assert.Equal(JsonValueKind.Object, hmr.ValueKind);
            Assert.True(hmr.GetProperty("running").GetBoolean());
            Assert.False(hmr.GetProperty("faulted").GetBoolean());
            Assert.True(hmr.GetProperty("converged").GetBoolean());
            Assert.Equal(0, hmr.GetProperty("pendingFiles").GetInt32());
            Assert.Equal(0, hmr.GetProperty("pendingCleanups").GetInt32());
            Assert.True(hmr.GetProperty("retentionGraceMilliseconds").GetDouble() > 0);
            var file = Assert.Single(hmr.GetProperty("files").EnumerateArray());
            Assert.Equal(Path.GetFullPath(watchedFile), file.GetProperty("file").GetString());
            Assert.Equal(2, file.GetProperty("generation").GetInt64());
            Assert.True(file.GetProperty("active").GetBoolean());

            // packages 的验证编译产物与 hmr 退役的 gen-1 各自按 owner 归位。
            var retired = state.GetProperty("retired").EnumerateArray().ToArray();
            var packageArtifact = Assert.Single(retired,
                entry => entry.GetProperty("owner").GetString() == "packages"
                    && entry.GetProperty("packageId").GetString() == "probe");
            Assert.True(packageArtifact.GetProperty("generation").GetInt64() >= 1);
            var hmrArtifact = Assert.Single(retired,
                entry => entry.GetProperty("owner").GetString() == "hmr");
            Assert.Equal(Path.GetFullPath(watchedFile), hmrArtifact.GetProperty("source").GetString());
            Assert.Equal(1, hmrArtifact.GetProperty("generation").GetInt64());
            Assert.Equal(JsonValueKind.Null, hmrArtifact.GetProperty("packageId").ValueKind);
        }
        finally
        {
            await watcher.DisposeAsync();
            await mounted.DisposeAsync();
            await context.DisposeAsync();
            Directory.Delete(dir, recursive: true);
        }
    }
}
