using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cordis.Loader;
using Cordis.Scripting;
using Cordis.Supervision;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cordis.Console.Tests;

/// <summary>ConsolePlugin 的 HTTP 面：页面、状态、patch 与动态包生命周期、SSE。</summary>
public class ConsolePluginHttpTests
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

    [Theory]
    [InlineData("")]
    [InlineData(",\"baseRevision\":null")]
    [InlineData(",\"baseRevision\":\"1\"")]
    [InlineData(",\"baseRevision\":1.5")]
    [InlineData(",\"baseRevision\":0")]
    [InlineData(",\"baseRevision\":-1")]
    [InlineData(",\"baseRevision\":9223372036854775808")]
    public async Task Apply_rejects_invalid_revision_without_mutation(string token)
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            var before = mounted.Snapshot();
            var facts = new List<CompositionUpdateFact>();
            context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, facts.Add);
            using var body = new StringContent(
                "{\"yaml\":\"patches: [{id: lifecycle-supervisor, disabled: true}]\"" + token + "}",
                System.Text.Encoding.UTF8, "application/json");
            using var response = await http.PostAsync(url + "/api/cordis/patch/apply", body);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("rejected", result.GetProperty("outcome").GetString());
            Assert.Equal(before.Revision, mounted.Revision);
            Assert.Equal(before.Generation, mounted.Generation);
            Assert.NotNull(context.Get<ILifecycleSupervisor>());
            var updateId = result.GetProperty("updateId").GetGuid();
            Assert.Equal(updateId, mounted.LastUpdate?.UpdateId);
            Assert.Equal([CompositionUpdatePhase.Rejected],
                facts.Where(fact => fact.UpdateId == updateId).Select(fact => fact.Phase));
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Apply_uses_preview_revision_and_stale_apply_returns_conflict()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            var preview = await http.PostAsJsonAsync(url + "/api/cordis/patch/preview", new
            {
                yaml = "patches:\n  - { id: lifecycle-supervisor, disabled: true }",
            });
            preview.EnsureSuccessStatusCode();
            var previewJson = await preview.Content.ReadFromJsonAsync<JsonElement>();
            var baseRevision = previewJson.GetProperty("baseRevision").GetInt64();

            var applied = await http.PostAsJsonAsync(url + "/api/cordis/patch/apply", new
            {
                yaml = "patches:\n  - { id: lifecycle-supervisor, disabled: true }",
                baseRevision,
            });
            applied.EnsureSuccessStatusCode();
            var appliedJson = await applied.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("completed", appliedJson.GetProperty("outcome").GetString());

            // 同一 base revision 再提交：当前 revision 已前进，必须结构化 conflict，
            // 不允许 lost update。
            var stale = await http.PostAsJsonAsync(url + "/api/cordis/patch/apply", new
            {
                yaml = "patches:\n  - { id: lifecycle-supervisor, disabled: false }",
                baseRevision,
            });
            stale.EnsureSuccessStatusCode();
            var staleJson = await stale.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("conflict", staleJson.GetProperty("outcome").GetString());
            // conflict 被结构化拒绝：组合 revision 停留在第一次成功提交后的值。
            Assert.Equal(appliedJson.GetProperty("revision").GetInt64(), mounted.Revision);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task New_http_client_observes_actual_rollback_failure_and_required_disposal()
    {
        await using var context = new Context();
        var attempts = 0;
        var catalog = new PluginCatalog();
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        catalog.Register("supervisor", () => new LifecycleSupervisorPlugin());
        catalog.Register("old", () => Plugin.From(_ =>
        {
            if (++attempts > 1) throw new InvalidOperationException("restore-failure-probe");
        }));
        catalog.Register("candidate", () => Plugin.From(_ => throw new InvalidOperationException("candidate-failure-probe")));
        var loader = new CompositionLoader(catalog);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        await using var mounted = await loader.LoadAsync(context,
            "plugins: [{id: supervisor, name: supervisor}, {id: console, name: console, config: {port: 0}}, {id: value, name: old}]");
        management.Attach(mounted);
        var url = context.Require<IConsoleEndpoint>().Url;
        JsonElement outcome;
        using (var first = new HttpClient())
        {
            using var response = await first.PostAsJsonAsync(url + "/api/cordis/patch/apply", new
            { yaml = "patches: [{id: value, replaceName: candidate}]", baseRevision = mounted.Revision });
            response.EnsureSuccessStatusCode();
            outcome = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("rollbackfailed", outcome.GetProperty("outcome").GetString());
        }
        using var reconnect = new HttpClient();
        var snapshot = await reconnect.GetFromJsonAsync<JsonElement>(url + "/api/cordis/state");
        Assert.Equal("faulted", snapshot.GetProperty("health").GetString());
        Assert.True(snapshot.GetProperty("disposalRequired").GetBoolean());
        Assert.Equal(outcome.GetProperty("updateId").GetGuid(), snapshot.GetProperty("lastUpdate").GetProperty("updateId").GetGuid());
        Assert.Equal("rollbackfailed", snapshot.GetProperty("lastUpdate").GetProperty("outcome").GetString());
        Assert.Equal("faulted", snapshot.GetProperty("supervisor").GetProperty("health").GetString());
    }

    [Fact]
    public async Task Serves_page_and_state()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();

            var page = await http.GetStringAsync(url + "/");
            Assert.Contains("Cordis", page);

            var state = await http.GetFromJsonAsync<JsonElement>(url + "/api/cordis/state");
            var rows = state.GetProperty("rows").EnumerateArray().ToArray();
            Assert.Equal(2, rows.Length);
            Assert.Contains(rows, row => row.GetProperty("id").GetString() == "console");
            Assert.Equal("console", state.GetProperty("selfRowId").GetString());
            var service = Assert.Single(
                state.GetProperty("services").EnumerateArray(),
                service => service.GetProperty("key").GetString() == typeof(IConsoleLog).FullName);
            // #194：服务的权威值代次必须上 wire，客户端据此区分 owner 代次与值代次。
            Assert.True(service.GetProperty("generation").GetInt64() > 0);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Dynamic_package_define_run_stop_roundtrips_through_log()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            const string source = """
                public sealed class ProbePlugin : Cordis.Plugin
                {
                    protected override void Apply(Cordis.Context ctx)
                    {
                        var log = ctx.Get<Cordis.Console.IConsoleLog>();
                        log?.Write("probe", "activated");
                        ctx.Effect(() => log?.Write("probe", "disposed"));
                    }
                }
                """;

            var define = await http.PostAsJsonAsync(
                url + "/api/cordis/packages/define", new { pluginId = "probe", source });
            define.EnsureSuccessStatusCode();

            var run = await http.PostAsJsonAsync(url + "/api/cordis/packages/run", new { pluginId = "probe" });
            run.EnsureSuccessStatusCode();

            var log = context.Require<IConsoleLog>();
            Assert.Contains(log.Snapshot(), line => line.Line == "activated");

            var stop = await http.PostAsJsonAsync(url + "/api/cordis/packages/stop", new { pluginId = "probe" });
            stop.EnsureSuccessStatusCode();
            Assert.Contains(log.Snapshot(), line => line.Line == "disposed");

            var state = await http.GetFromJsonAsync<JsonElement>(url + "/api/cordis/state");
            var package = state.GetProperty("packages").EnumerateArray().Single();
            Assert.False(package.GetProperty("running").GetBoolean());
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Package_state_exposes_failed_phase_generation_and_detached_failure()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            const string source = """
                public sealed class FailedProbe : Cordis.Plugin
                {
                    protected override void Apply(Cordis.Context ctx)
                        => throw new System.InvalidOperationException("package-state-probe");
                }
                """;
            using var define = await http.PostAsJsonAsync(
                url + "/api/cordis/packages/define", new { pluginId = "failed-probe", source });
            define.EnsureSuccessStatusCode();
            using var run = await http.PostAsJsonAsync(url + "/api/cordis/packages/run", new { pluginId = "failed-probe" });
            Assert.False(run.IsSuccessStatusCode);

            var state = await http.GetFromJsonAsync<JsonElement>(url + "/api/cordis/state");
            var package = Assert.Single(state.GetProperty("packages").EnumerateArray());
            Assert.Equal("failed", package.GetProperty("phase").GetString());
            Assert.False(package.GetProperty("running").GetBoolean());
            // 首次 candidate 失败，没有已提交 generation。
            Assert.Equal(0, package.GetProperty("generation").GetInt64());
            Assert.Contains("FailedProbe", package.GetProperty("lastFailure").GetProperty("message").GetString());
            Assert.Equal(source, package.GetProperty("next").GetProperty("serverSource").GetString());
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("run")]
    [InlineData("stop")]
    [InlineData("rollback")]
    [InlineData("undefine")]
    public async Task Cancelled_queued_package_request_does_not_mutate_after_gate_releases(string operation)
    {
        using var probe = new PackageRequestProbe();
        var (context, mounted, url) = await BootAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string>? holding = null;
        try
        {
            var packages = context.Require<DynamicPackageRegistry>();
            await PrepareCancellationPackageAsync(packages);
            packages.Define("holder", CancellationSource, "cordis-console", clientSource: "export {};");
            var before = Assert.Single(packages.List(), package => package.PluginId == "cancel-probe");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            packages.PublicationChanged += async publication =>
            {
                if (publication.PluginId != "holder" || !publication.Published) return;
                entered.TrySetResult();
                await release.Task.WaitAsync(timeout.Token);
            };
            holding = packages.RunAsync("holder").AsTask();
            await entered.Task.WaitAsync(timeout.Token);

            using var http = new HttpClient();
            using var cancellation = new CancellationTokenSource();
            var request = http.PostAsJsonAsync(url + "/api/cordis/packages/" + operation + probe.Query,
                new { pluginId = "cancel-probe" }, cancellation.Token);
            await probe.Dispatched.Task.WaitAsync(timeout.Token);
            Assert.False(probe.Settled.Task.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            await probe.Aborted.Task.WaitAsync(timeout.Token);

            release.TrySetResult();
            await holding.WaitAsync(timeout.Token);
            await probe.Settled.Task.WaitAsync(timeout.Token);
            var after = Assert.Single(packages.List(), package => package.PluginId == "cancel-probe");
            Assert.Equal(before, after);
        }
        finally
        {
            release.TrySetResult();
            if (holding is not null) await holding.WaitAsync(timeout.Token);
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("run")]
    [InlineData("stop")]
    [InlineData("rollback")]
    [InlineData("undefine")]
    public async Task Cancelled_admitted_package_request_waits_for_authoritative_settlement(string operation)
    {
        using var probe = new PackageRequestProbe();
        var (context, mounted, url) = await BootAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var packages = context.Require<DynamicPackageRegistry>();
            await PrepareCancellationPackageAsync(packages);
            var before = Assert.Single(packages.List());
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            packages.PublicationChanged += async publication =>
            {
                if (publication.PluginId != "cancel-probe") return;
                entered.TrySetResult();
                await release.Task.WaitAsync(timeout.Token);
                committed.TrySetResult();
            };

            using var http = new HttpClient();
            using var cancellation = new CancellationTokenSource();
            var request = http.PostAsJsonAsync(url + "/api/cordis/packages/" + operation + probe.Query,
                new { pluginId = "cancel-probe" }, cancellation.Token);
            await entered.Task.WaitAsync(timeout.Token);
            await probe.Dispatched.Task.WaitAsync(timeout.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            await probe.Aborted.Task.WaitAsync(timeout.Token);
            Assert.False(committed.Task.IsCompleted);
            Assert.False(probe.Settled.Task.IsCompleted);

            release.TrySetResult();
            await probe.Settled.Task.WaitAsync(timeout.Token);
            Assert.True(committed.Task.IsCompletedSuccessfully);
            Assert.Null(probe.Failure);
            if (operation == "undefine")
            {
                Assert.Empty(packages.List());
            }
            else
            {
                var after = Assert.Single(packages.List());
                Assert.Equal(operation == "stop" ? DynamicPackagePhase.Stopped : DynamicPackagePhase.Active,
                    after.Phase);
                Assert.Equal(operation == "rollback" ? 1 : 2, after.CurrentVersion);
                Assert.Null(after.LastFailure);
                if (operation == "stop") Assert.Null(after.RunId);
                else Assert.NotEqual(before.RunId, after.RunId);
            }
        }
        finally
        {
            release.TrySetResult();
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    private const string CancellationSource = """
        public sealed class CancellationProbe : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context) { }
        }
        """;

    private static async Task PrepareCancellationPackageAsync(DynamicPackageRegistry packages)
    {
        packages.Define("cancel-probe", CancellationSource, "cordis-console", clientSource: "export {};");
        packages.Define("cancel-probe", CancellationSource, "cordis-console", clientSource: "export {};");
        await packages.RunAsync("cancel-probe");
    }

    // 只在测试宿主插入观察 middleware；真实 Kestrel、路由和 registry 均不替换。
    private sealed class PackageRequestProbe : IStartupFilter, IDisposable
    {
        private readonly List<IDisposable> _subscriptions = [];
        public string Query { get; } = "?cancellationProbe=" + Guid.NewGuid().ToString("N");
        public TaskCompletionSource Dispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Aborted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? Failure { get; private set; }

        public PackageRequestProbe()
        {
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(new CallbackObserver<DiagnosticListener>(listener =>
            {
                if (listener.Name != "Microsoft.Extensions.Hosting") return;
                _subscriptions.Add(listener.Subscribe(new CallbackObserver<KeyValuePair<string, object?>>(entry =>
                {
                    if (entry.Key == "HostBuilding" && entry.Value is IHostBuilder builder)
                        builder.ConfigureServices((_, services) => services.AddSingleton<IStartupFilter>(this));
                })));
            })));
        }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, continuation) =>
            {
                if (http.Request.QueryString.Value != Query)
                {
                    await continuation(http);
                    return;
                }

                // 预读完整 JSON，让真实 endpoint 同步运行到 registry 的异步 gate/participant，
                // Dispatched 不会把尚未读完请求体误当成已经排队。取消与退出都有服务器端确认。
                await using var body = new MemoryStream();
                await http.Request.Body.CopyToAsync(body, http.RequestAborted);
                body.Position = 0;
                http.Request.Body = body;
                using var registration = http.RequestAborted.Register(() => Aborted.TrySetResult());
                try
                {
                    var pending = continuation(http);
                    Dispatched.TrySetResult();
                    await pending;
                }
                catch (Exception failure)
                {
                    Failure = failure;
                    throw;
                }
                finally
                {
                    Settled.TrySetResult();
                }
            });
            next(app);
        };

        public void Dispose()
        {
            foreach (var subscription in _subscriptions) subscription.Dispose();
        }
    }

    private sealed class CallbackObserver<T>(Action<T> callback) : IObserver<T>
    {
        public void OnNext(T value) => callback(value);
        public void OnCompleted() { }
        public void OnError(Exception error) => throw error;
    }

    [Fact]
    public async Task Define_rejects_broken_source_and_patch_preview_reports_invalid()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();

            var define = await http.PostAsJsonAsync(
                url + "/api/cordis/packages/define", new { pluginId = "broken", source = "not csharp" });
            Assert.Equal(HttpStatusCode.BadRequest, define.StatusCode);
            var failure = await define.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Contains("Compilation", failure.GetProperty("error").GetString());

            var preview = await http.PostAsJsonAsync(
                url + "/api/cordis/patch/preview", new { yaml = "patches:\n  - { id: ghost, name: nope }" });
            preview.EnsureSuccessStatusCode();
            var body = await preview.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(body.GetProperty("valid").GetBoolean());
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Retained_console_supervisor_and_client_snapshots_do_not_pin_dynamic_artifacts()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            var packages = context.Require<Cordis.Scripting.DynamicPackageRegistry>();
            var publications = new List<Cordis.Scripting.DynamicPackagePublication>();
            packages.PublicationChanged += publication =>
            {
                publications.Add(publication);
                return ValueTask.CompletedTask;
            };
            packages.Define("reclaim", """
                public sealed class SnapshotProbe : Cordis.Plugin
                {
                    protected override void Apply(Cordis.Context context)
                        => context.Events.EmitContained(Cordis.LifecycleEvents.Error,
                            new ProbeException(), "snapshot-reclaim");
                    private sealed class ProbeException : System.Exception
                    {
                        public ProbeException() : base("detached collectible incident") { }
                    }
                }
                """, "cordis-console", clientSource: "export const snapshot = true;");
            using var run = await http.PostAsJsonAsync(url + "/api/cordis/packages/run", new { pluginId = "reclaim" });
            run.EnsureSuccessStatusCode();
            var state = await http.GetFromJsonAsync<JsonElement>(url + "/api/cordis/state");
            var supervisor = context.Require<ILifecycleSupervisor>().Snapshot();
            var packageSnapshot = packages.List();
            Assert.Contains("detached collectible incident", state.ToString(), StringComparison.Ordinal);
            Assert.True(Assert.Single(publications).Published);
            using var undefine = await http.PostAsJsonAsync(url + "/api/cordis/packages/undefine", new { pluginId = "reclaim" });
            undefine.EnsureSuccessStatusCode();
            var retired = packages.RetiredAssemblies;
            Assert.Equal(2, retired.Count);
            for (var attempt = 0; attempt < 12 && retired.Any(entry => entry.IsRetained); attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(50);
            }

            Assert.All(retired, entry => Assert.False(entry.IsRetained));
            GC.KeepAlive(state);
            GC.KeepAlive(supervisor);
            GC.KeepAlive(packageSnapshot);
            GC.KeepAlive(publications);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task State_exposes_late_supervisor_snapshot_without_exception_payload()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            context.Events.EmitContained(
                LifecycleEvents.Error,
                new InvalidOperationException("late incident"),
                "service/console",
                new LifecycleCorrelation(
                    "console-incident", LifecycleIdentityKind.Service, "console", 1,
                    LifecycleOperationKind.ServiceStart));

            using var http = new HttpClient();
            var state = await http.GetFromJsonAsync<JsonElement>(url + "/api/cordis/state");
            var supervisor = state.GetProperty("supervisor");
            Assert.Equal("degraded", supervisor.GetProperty("health").GetString());
            var incident = Assert.Single(supervisor.GetProperty("incidents").EnumerateArray());
            Assert.Equal("late incident", incident.GetProperty("summary").GetString());
            Assert.False(incident.TryGetProperty("exception", out _));
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task State_and_existing_and_reconnected_sse_follow_exact_supervisor_authority(bool initiallyPresent)
    {
        await using var context = new Context();
        var first = new ProbeSupervisor("first");
        if (initiallyPresent) await context.Provide<ILifecycleSupervisor>(first).Completion;
        var catalog = new PluginCatalog();
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        var loader = new CompositionLoader(catalog);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        await using var mounted = await loader.LoadAsync(context,
            "plugins: [{id: console, name: console, config: {port: 0}}]");
        management.Attach(mounted);
        var endpoint = context.Require<IConsoleEndpoint>();
        using var http = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await http.GetAsync(endpoint.Url + "/api/cordis/events",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        if (!initiallyPresent)
        {
            var state = await http.GetFromJsonAsync<JsonElement>(endpoint.Url + "/api/cordis/state", timeout.Token);
            Assert.Equal(JsonValueKind.Null, state.GetProperty("supervisor").ValueKind);
            await context.Provide<ILifecycleSupervisor>(first).Completion;
        }
        Assert.Equal(1, first.SubscriberCount);
        await first.EmitAsync("first-live");
        await ReadIncidentAsync(reader, "first-live", timeout.Token);
        var retiredCallback = first.CaptureCallback();

        var second = new ProbeSupervisor("second");
        await context.SetAsync<ILifecycleSupervisor>(second);
        Assert.Same(endpoint, context.Require<IConsoleEndpoint>());
        Assert.Equal(0, first.SubscriberCount);
        Assert.Equal(1, second.SubscriberCount);
        await AssertSupervisorAsync("second");
        await retiredCallback(ProbeSupervisor.Incident("retired-leak", 999));
        await second.EmitAsync("second-live");
        await ReadIncidentAsync(reader, "second-live", timeout.Token);

        await context.RemoveAsync<ILifecycleSupervisor>();
        Assert.Equal(0, second.SubscriberCount);
        var absent = await http.GetFromJsonAsync<JsonElement>(endpoint.Url + "/api/cordis/state", timeout.Token);
        Assert.Equal(JsonValueKind.Null, absent.GetProperty("supervisor").ValueKind);
        var third = new ProbeSupervisor("third");
        await context.Provide<ILifecycleSupervisor>(third).Completion;
        await AssertSupervisorAsync("third");
        await third.EmitAsync("third-live");
        await ReadIncidentAsync(reader, "third-live", timeout.Token);

        using var reconnect = await http.GetAsync(endpoint.Url + "/api/cordis/events",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reconnectedReader = new StreamReader(await reconnect.Content.ReadAsStreamAsync(timeout.Token));
        await third.EmitAsync("reconnected-live");
        await ReadIncidentAsync(reconnectedReader, "reconnected-live", timeout.Token);
        // ledger 聚合后 supervisor 只有挂载期的一份持久订阅；连接数不再影响订阅数。
        Assert.Equal(1, third.SubscriberCount);

        async Task AssertSupervisorAsync(string summary)
        {
            var state = await http.GetFromJsonAsync<JsonElement>(endpoint.Url + "/api/cordis/state", timeout.Token);
            Assert.Equal(summary, state.GetProperty("supervisor").GetProperty("incidents")[0]
                .GetProperty("summary").GetString());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sse_preserves_same_sequence_upgrades_after_live_or_replayed_incident(bool replay)
    {
        await using var context = new Context();
        var supervisor = new ProbeSupervisor("original");
        await context.Provide<ILifecycleSupervisor>(supervisor).Completion;
        var catalog = new PluginCatalog();
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        var loader = new CompositionLoader(catalog);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        await using var mounted = await loader.LoadAsync(context,
            "plugins: [{id: console, name: console, config: {port: 0}}]");
        management.Attach(mounted);
        using var http = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await http.GetAsync(context.Require<IConsoleEndpoint>().Url + "/api/cordis/events",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var original = replay ? supervisor.Snapshot().Incidents[0] : ProbeSupervisor.Incident("live-original", 2);
        if (!replay) await supervisor.EmitAsync(original);
        await ReadIncidentAsync(reader, original.Summary, timeout.Token);
        await supervisor.EmitAsync(original);
        var upgraded = original with
        {
            Severity = LifecycleSeverity.Faulted,
            RequiredAction = "rebuild owning runtime",
        };
        await supervisor.EmitAsync(upgraded);
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            using var json = JsonDocument.Parse(line[6..]);
            if (json.RootElement.ValueKind != JsonValueKind.Object) continue;
            if (!json.RootElement.TryGetProperty("seq", out var seq) || seq.GetInt64() != original.Seq) continue;
            Assert.Equal("faulted", json.RootElement.GetProperty("severity").GetString());
            Assert.Equal(upgraded.RequiredAction, json.RootElement.GetProperty("requiredAction").GetString());
            return;
        }
        Assert.Fail("SSE ended before same-sequence severity upgrade");
    }

    [Fact]
    public async Task Sse_replay_cannot_regress_to_delayed_presnapshot_version()
    {
        await using var context = new Context();
        var supervisor = new ReplayRaceSupervisor();
        await context.Provide<ILifecycleSupervisor>(supervisor).Completion;
        var catalog = new PluginCatalog();
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        var loader = new CompositionLoader(catalog);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        await using var mounted = await loader.LoadAsync(context,
            "plugins: [{id: console, name: console, config: {port: 0}}]");
        management.Attach(mounted);
        using var http = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var url = context.Require<IConsoleEndpoint>().Url;
        using var response = await http.GetAsync(url + "/api/cordis/events",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        await AssertNextActionAsync(reader, "rebuild owning runtime");

        // Subscribe 已捕获旧版本；历史先升级并完成 replay，才放行旧 callback 和排在其后的升级。
        supervisor.ReleaseDelivery.TrySetResult();
        await supervisor.Delivery.WaitAsync(timeout.Token);
        context.Require<IConsoleLog>().Write("test", "delivery-drained");
        var drained = false;
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            using var json = JsonDocument.Parse(line[6..]);
            if (json.RootElement.ValueKind != JsonValueKind.Object) continue;
            if (json.RootElement.TryGetProperty("severity", out _))
                Assert.Fail("unchanged or superseded incident followed authoritative replay: " + line);
            if (line.Contains("delivery-drained", StringComparison.Ordinal))
            {
                drained = true;
                break;
            }
        }
        Assert.True(drained, "SSE ended before delivery drain marker");

        // 同 severity 的 action 更新也必须可见；重新连接应 replay 此最新值。
        await supervisor.ChangeActionAsync("restart replacement runtime");
        await AssertNextActionAsync(reader, "restart replacement runtime");
        using var reconnect = await http.GetAsync(url + "/api/cordis/events",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reconnectedReader = new StreamReader(await reconnect.Content.ReadAsStreamAsync(timeout.Token));
        await AssertNextActionAsync(reconnectedReader, "restart replacement runtime");

        async Task AssertNextActionAsync(StreamReader source, string action)
        {
            while (await source.ReadLineAsync(timeout.Token) is { } line)
            {
                if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                using var json = JsonDocument.Parse(line[6..]);
                if (json.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (!json.RootElement.TryGetProperty("severity", out _)) continue;
                Assert.Equal(1, json.RootElement.GetProperty("seq").GetInt64());
                Assert.Equal("faulted", json.RootElement.GetProperty("severity").GetString());
                Assert.Equal(action, json.RootElement.GetProperty("requiredAction").GetString());
                return;
            }
            Assert.Fail("SSE ended before current incident");
        }
    }

    private sealed class ReplayRaceSupervisor : ILifecycleSupervisor
    {
        private LifecycleIncident _current = ProbeSupervisor.Incident("race", 1);
        private readonly List<Func<LifecycleIncident, ValueTask>> _subscribers = [];
        public TaskCompletionSource ReleaseDelivery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Delivery { get; private set; } = Task.CompletedTask;

        public IDisposable Subscribe(Context owner, Func<LifecycleIncident, ValueTask> handler)
        {
            _subscribers.Add(handler);
            if (_subscribers.Count == 1)
            {
                var original = _current;
                Delivery = DeliverAsync();
                _current = original with
                {
                    Severity = LifecycleSeverity.Faulted,
                    RequiredAction = "rebuild owning runtime",
                };

                async Task DeliverAsync()
                {
                    await ReleaseDelivery.Task.WaitAsync(owner.Scope.Cancellation);
                    await handler(original);
                    await handler(_current);
                }
            }
            return owner.Scope.OnDispose(() =>
            {
                _subscribers.Remove(handler);
                return ValueTask.CompletedTask;
            });
        }

        public LifecycleHealthSnapshot Snapshot() => new()
        {
            Health = LifecycleHealthState.Faulted,
            Incidents = [_current],
        };

        public async ValueTask ChangeActionAsync(string action)
        {
            _current = _current with { RequiredAction = action };
            foreach (var handler in _subscribers.ToArray()) await handler(_current);
        }
    }

    private static async Task ReadIncidentAsync(StreamReader reader, string summary, CancellationToken cancellation)
    {
        while (await reader.ReadLineAsync(cancellation) is { } line)
        {
            Assert.DoesNotContain("retired-leak", line, StringComparison.Ordinal);
            if (line.StartsWith("data: ", StringComparison.Ordinal) && line.Contains(summary, StringComparison.Ordinal)) return;
        }
        Assert.Fail("SSE ended before incident " + summary);
    }

    private sealed class ProbeSupervisor(string source) : ILifecycleSupervisor
    {
        private readonly List<Func<LifecycleIncident, ValueTask>> _subscribers = [];
        private long _seq = 1;
        public int SubscriberCount => _subscribers.Count;
        private readonly Dictionary<long, LifecycleIncident> _history = new() { [1] = Incident(source, 1) };
        public LifecycleHealthSnapshot Snapshot() => new()
        {
            Health = LifecycleHealthState.Degraded,
            Incidents = _history.Values.OrderBy(incident => incident.Seq).ToArray(),
        };
        public IDisposable Subscribe(Context owner, Func<LifecycleIncident, ValueTask> handler)
        {
            _subscribers.Add(handler);
            var subscription = new ProbeSubscription(() => _subscribers.Remove(handler));
            owner.OnDispose(subscription.Dispose);
            return subscription;
        }
        private sealed class ProbeSubscription(Action dispose) : IDisposable
        {
            private Action? _dispose = dispose;
            public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
        }
        public Func<LifecycleIncident, ValueTask> CaptureCallback() => Assert.Single(_subscribers);
        public ValueTask EmitAsync(string summary) => EmitAsync(Incident(summary, ++_seq));
        public async ValueTask EmitAsync(LifecycleIncident incident)
        {
            _history[incident.Seq] = incident;
            foreach (var callback in _subscribers.ToArray()) await callback(incident);
        }
        public static LifecycleIncident Incident(string summary, long seq) => new()
        {
            Seq = seq,
            Timestamp = DateTimeOffset.UtcNow,
            Severity = LifecycleSeverity.Degraded,
            Source = "probe",
            Summary = summary,
            Recoverability = "test",
            RequiredAction = "test",
        };
    }

    [Fact]
    public async Task Events_streams_log_lines_over_sse()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var request = new HttpRequestMessage(HttpMethod.Get, url + "/api/cordis/events");
            using var response = await http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var reader = new StreamReader(stream);

            context.Require<IConsoleLog>().Write("test", "sse-line");

            var sawEvent = false;
            var sawData = false;
            while (!timeout.IsCancellationRequested && (!sawEvent || !sawData))
            {
                var line = await reader.ReadLineAsync(timeout.Token);
                if (line is null) break;
                if (line == "event: log") sawEvent = true;
                if (line.Contains("sse-line", StringComparison.Ordinal)) sawData = true;
            }

            Assert.True(sawEvent && sawData, "expected an SSE log frame carrying the written line");
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }
    /// <summary>读一帧完整 SSE（id/event/data），返回 (seq, event, data)。</summary>
    private static async Task<(long Seq, string Event, JsonElement Data)> ReadFrameAsync(StreamReader reader, CancellationToken cancellation)
    {
        long seq = 0;
        var name = "";
        string? data = null;
        while (await reader.ReadLineAsync(cancellation) is { } line)
        {
            if (line.Length == 0)
            {
                if (data is not null)
                    return (seq, name, JsonDocument.Parse(data).RootElement.Clone());
                continue;
            }
            if (line.StartsWith("id: ", StringComparison.Ordinal)) seq = long.Parse(line[4..]);
            else if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
        }
        Assert.Fail("SSE ended before a complete frame");
        return default;
    }

    [Fact]
    public async Task Events_replay_ledger_history_and_resume_from_the_cursor()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        var loader = new CompositionLoader(catalog);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        await using var mounted = await loader.LoadAsync(context,
            "plugins: [{id: console, name: console, config: {port: 0}}]");
        management.Attach(mounted);
        var url = context.Require<IConsoleEndpoint>().Url;
        var log = context.Require<IConsoleLog>();
        using var http = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 首连：ready 带 epoch，随后写入的日志事实带单调 seq id。
        using var first = await http.GetAsync(url + "/api/cordis/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var firstReader = new StreamReader(await first.Content.ReadAsStreamAsync(timeout.Token));
        var ready = await ReadFrameAsync(firstReader, timeout.Token);
        Assert.Equal("ready", ready.Event);
        var epoch = ready.Data.GetProperty("epoch").GetString()!;
        log.Write("test", "history-fact");
        long factSeq = 0;
        while (true)
        {
            var frame = await ReadFrameAsync(firstReader, timeout.Token);
            if (frame.Event == "log" && frame.Data.GetRawText().Contains("history-fact", StringComparison.Ordinal))
            {
                factSeq = frame.Seq;
                break;
            }
        }
        Assert.True(factSeq > 0);

        // 重连（带 epoch + 游标）：不重放旧事实，只收新事实。
        using var reconnect = await http.GetAsync($"{url}/api/cordis/events?from={factSeq}&epoch={epoch}",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var secondReader = new StreamReader(await reconnect.Content.ReadAsStreamAsync(timeout.Token));
        log.Write("test", "post-reconnect-fact");
        while (true)
        {
            var frame = await ReadFrameAsync(secondReader, timeout.Token);
            if (frame.Event == "ready")
            {
                Assert.Equal(epoch, frame.Data.GetProperty("epoch").GetString());
                continue;
            }
            Assert.DoesNotContain("history-fact", frame.Data.GetRawText(), StringComparison.Ordinal);
            if (frame.Event == "log" && frame.Data.GetRawText().Contains("post-reconnect-fact", StringComparison.Ordinal))
            {
                Assert.True(frame.Seq > factSeq);
                return;
            }
        }
    }

    [Fact]
    public async Task Events_resync_when_the_epoch_does_not_match()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        var loader = new CompositionLoader(catalog);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        await using var mounted = await loader.LoadAsync(context,
            "plugins: [{id: console, name: console, config: {port: 0}}]");
        management.Attach(mounted);
        using var http = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var url = context.Require<IConsoleEndpoint>().Url;

        // 上一次连接属于另一个进程代：不伪造历史，第一帧就是 resync（带当前 epoch）。
        using var response = await http.GetAsync(url + "/api/cordis/events?from=0&epoch=stale-epoch",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var frame = await ReadFrameAsync(reader, timeout.Token);
        Assert.Equal("resync", frame.Event);
        Assert.NotEqual("stale-epoch", frame.Data.GetProperty("epoch").GetString());
    }
}
