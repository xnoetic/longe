using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cordis.Loader;
using Cordis.Supervision;

namespace Cordis.Console.Tests;

/// <summary>
/// #196 playground 第二面：`events/listeners`、`events/trace`、`events/traces`、
/// `events/dispatch`（demo 事件白名单 + 五种模式）、`scopes` 与 `scenarios/*`，
/// 全部经真实 Kestrel 端点走一遍。
/// </summary>
public class ConsoleEventOpsHttpTests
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
          - id: demo-events
            name: console-demo-events
        """;

    private sealed class ForeignTracer : IEventTracer
    {
        public int Seen;
        public void OnDispatch(in EventDispatchTrace trace) => Interlocked.Increment(ref Seen);
    }

    private static async Task<(Context Context, MountedComposition Mounted, string Url)> BootAsync()
    {
        var catalog = new PluginCatalog();
        catalog.Register("lifecycle-supervisor", () => new LifecycleSupervisorPlugin());
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        catalog.Register("console-demo-events", () => new ConsoleDemoPlugin());
        var context = new Context();
        var loader = new CompositionLoader(catalog, _ => null);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        var mounted = await loader.LoadAsync(context, Composition);
        management.Attach(mounted);
        await context.StartAsync();
        return (context, mounted, context.Require<IConsoleEndpoint>().Url);
    }

    private static async Task<JsonElement> Call(HttpClient http, string url, string operation, object body)
    {
        using var response = await http.PostAsJsonAsync(url + "/api/cordis/" + operation, body);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static IEnumerable<JsonElement> Flatten(JsonElement node)
    {
        yield return node;
        foreach (var child in node.GetProperty("children").EnumerateArray())
        {
            foreach (var descendant in Flatten(child))
            {
                yield return descendant;
            }
        }
    }

    [Fact]
    public async Task Listeners_returns_registry_and_demo_contracts()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            var snapshot = await Call(http, url, "events/listeners", new { });
            var listeners = snapshot.GetProperty("listeners");
            Assert.True(listeners.GetArrayLength() > 0);
            Assert.Contains(listeners.EnumerateArray(),
                listener => listener.GetProperty("event").GetString() == "demo/emit");
            var contracts = snapshot.GetProperty("contracts").EnumerateArray()
                .Select(contract => contract.GetProperty("event").GetString()).ToArray();
            Assert.Contains("demo/serial", contracts);
            Assert.Contains("demo/waterfall", contracts);
            Assert.Contains("heartbeat/tick", contracts);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Dispatch_runs_each_mode_and_returns_faults_as_payload()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            // serial：A 返回 null、B bail，C 不得到达。
            var serial = await Call(http, url, "events/dispatch", new { @event = "demo/serial", mode = "serial" });
            Assert.Equal("bail:B", serial.GetProperty("result").GetString());
            Assert.Equal(JsonValueKind.Null, serial.GetProperty("fault").ValueKind);
            // bail 与 serial 同语义。
            var bail = await Call(http, url, "events/dispatch", new { @event = "demo/serial", mode = "bail" });
            Assert.Equal("bail:B", bail.GetProperty("result").GetString());
            // waterfall：两个包裹 listener 嵌套服务端 terminal。
            var waterfall = await Call(http, url, "events/dispatch", new { @event = "demo/waterfall", mode = "waterfall" });
            Assert.Equal("A(B(terminal))", waterfall.GetProperty("result").GetString());
            // fail：普通派发把 listener 异常作为 payload 返回（200 + fault）。
            var fail = await Call(http, url, "events/dispatch", new { @event = "demo/fail", mode = "emit" });
            Assert.Equal("demo listener failure", fail.GetProperty("fault").GetString());
            Assert.Equal("InvalidOperationException", fail.GetProperty("faultType").GetString());
            // emit 模式返回值忽略。
            var emit = await Call(http, url, "events/dispatch", new { @event = "demo/emit", mode = "emit", args = new object[] { "x" } });
            Assert.True(emit.GetProperty("settled").GetBoolean());
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Dispatch_rejects_non_allowlisted_events_and_bad_arity()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            using var foreign = await http.PostAsJsonAsync(url + "/api/cordis/events/dispatch",
                new { @event = "session/created", mode = "emit" });
            Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
            var foreignBody = await foreign.Content.ReadAsStringAsync();
            Assert.Contains("not-demo-event", foreignBody);

            using var arity = await http.PostAsJsonAsync(url + "/api/cordis/events/dispatch",
                new { @event = "heartbeat/tick", mode = "emit", args = Array.Empty<object>() });
            Assert.Equal(HttpStatusCode.BadRequest, arity.StatusCode);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Trace_records_dispatches_and_reports_foreign_tracer_honestly()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            var enable = await Call(http, url, "events/trace", new { enabled = true });
            Assert.True(enable.GetProperty("tracing").GetBoolean());
            Assert.False(enable.GetProperty("foreign").GetBoolean());

            await Call(http, url, "events/dispatch", new { @event = "demo/emit", mode = "emit" });
            var traces = await Call(http, url, "events/traces", new { });
            Assert.True(traces.GetProperty("tracing").GetBoolean());
            var entries = traces.GetProperty("traces").EnumerateArray().ToArray();
            Assert.Contains(entries, trace =>
                trace.GetProperty("event").GetString() == "demo/emit"
                && trace.GetProperty("mode").GetString() == "emit");
            // 派发窗口也带着 trace 返回（只数 demo/emit，窗口内可能混有并发事实）。
            var dispatch = await Call(http, url, "events/dispatch", new { @event = "demo/emit", mode = "emit" });
            Assert.True(dispatch.GetProperty("traced").GetBoolean());
            Assert.Equal(2, dispatch.GetProperty("traces").EnumerateArray()
                .Count(trace => trace.GetProperty("event").GetString() == "demo/emit"));

            // foreign tracer：如实报告，不覆盖不卸载。
            var foreign = new ForeignTracer();
            context.Events.Tracer = foreign;
            var denied = await Call(http, url, "events/trace", new { enabled = true });
            Assert.False(denied.GetProperty("tracing").GetBoolean());
            Assert.True(denied.GetProperty("foreign").GetBoolean());
            Assert.Same(foreign, context.Events.Tracer);
            var disable = await Call(http, url, "events/trace", new { enabled = false });
            Assert.False(disable.GetProperty("tracing").GetBoolean());
            Assert.True(disable.GetProperty("foreign").GetBoolean());
            Assert.Same(foreign, context.Events.Tracer);
            context.Events.Tracer = null;

            // 重新启用后 clear 清空缓冲。
            await Call(http, url, "events/trace", new { enabled = true });
            var cleared = await Call(http, url, "events/traces", new { clear = true });
            Assert.Equal(0, cleared.GetProperty("count").GetInt32());
            Assert.Equal(0, cleared.GetProperty("traces").GetArrayLength());
            await Call(http, url, "events/trace", new { enabled = false });
            Assert.Null(context.Events.Tracer);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Scopes_returns_rooted_tree_with_dispose_order_labels()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            var scopes = await Call(http, url, "scopes", new { });
            Assert.True(scopes.GetProperty("rooted").GetBoolean());
            var root = scopes.GetProperty("scope");
            Assert.Equal("active", root.GetProperty("state").GetString());
            // 树必须真的递归到 fiber scope：demo 插件 fiber 注册过 on:demo/* disposer。
            var flat = Flatten(root).ToArray();
            Assert.Contains(flat, node => node.GetProperty("fiberId").ValueKind == JsonValueKind.String);
            Assert.Contains(flat, node => node.GetProperty("disposers").EnumerateArray()
                .Any(disposer => disposer.GetString() == "on:demo/emit"));
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Scenarios_list_and_run_pass_with_exportable_evidence()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            using var http = new HttpClient();
            var list = await Call(http, url, "scenarios/list", new { });
            var ids = list.GetProperty("scenarios").EnumerateArray()
                .Select(scenario => scenario.GetProperty("id").GetString()).ToArray();
            Assert.Contains("provider-flap", ids);
            Assert.Contains("nested-apply-bubbles", ids);
            Assert.Contains("alc-reclaim", ids);
            Assert.Contains("concurrent-patch", ids);

            var flap = await Call(http, url, "scenarios/run", new { id = "provider-flap" });
            Assert.True(flap.GetProperty("outcome").GetString() == "pass",
                $"provider-flap: {flap.GetRawText()}");
            Assert.Equal(3, flap.GetProperty("steps").GetArrayLength());
            Assert.NotEqual(JsonValueKind.Null, flap.GetProperty("evidence").ValueKind);

            var patch = await Call(http, url, "scenarios/run", new { id = "concurrent-patch" });
            Assert.True(patch.GetProperty("outcome").GetString() == "pass",
                $"concurrent-patch: {patch.GetRawText()}");

            using var unknown = await http.PostAsJsonAsync(url + "/api/cordis/scenarios/run", new { id = "nope" });
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }
}
